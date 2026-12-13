CREATE TABLE statement.Artifact
(
    StatementId uniqueidentifier NOT NULL REFERENCES statement.Snapshot(StatementId),
    Family varchar(40) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Profile varchar(40) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Filename varchar(77) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ByteLength int NOT NULL CHECK (ByteLength BETWEEN 1 AND 16777216),
    Sha256 binary(32) NOT NULL,
    Bytes varbinary(max) NOT NULL,
    PRIMARY KEY (StatementId, Family),
    CHECK (DATALENGTH(Bytes) = ByteLength AND HASHBYTES('SHA2_256', Bytes) = Sha256)
);
GO
CREATE TRIGGER statement.ArtifactImmutable ON statement.Artifact
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51300, 'Committed statement artifacts are immutable.', 1;
END;
GO
CREATE FUNCTION statement.IsArtifactToken(@value nvarchar(max))
RETURNS bit
AS
BEGIN
    IF @value IS NULL OR DATALENGTH(@value) NOT BETWEEN 2 AND 80 RETURN 0;
    DECLARE @index int = 1, @length int = DATALENGTH(@value) / 2, @code int;
    WHILE @index <= @length
    BEGIN
        SET @code = UNICODE(SUBSTRING(@value COLLATE Latin1_General_100_BIN2, @index, 1));
        IF @code NOT BETWEEN 48 AND 57 AND @code NOT BETWEEN 97 AND 122
            AND (@index IN (1, @length) OR @code NOT IN (45, 46)) RETURN 0;
        SET @index += 1;
    END;
    RETURN 1;
END;
GO
CREATE PROCEDURE statement.CommitArtifact
    @StatementId uniqueidentifier, @Family nvarchar(max), @Profile nvarchar(max),
    @Filename nvarchar(max), @ByteLength int, @Sha256 varbinary(max), @Bytes varbinary(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        IF @StatementId IS NULL OR @StatementId = '00000000-0000-0000-0000-000000000000'
            OR statement.IsArtifactToken(@Family) <> 1 OR statement.IsArtifactToken(@Profile) <> 1
            OR @ByteLength IS NULL OR @ByteLength NOT BETWEEN 1 AND 16777216
            OR @Bytes IS NULL OR DATALENGTH(@Bytes) <> @ByteLength
            OR @Sha256 IS NULL OR DATALENGTH(@Sha256) <> 32 OR HASHBYTES('SHA2_256', @Bytes) <> @Sha256
            THROW 51301, 'Invalid artifact metadata, length or digest.', 1;

        DECLARE @expectedFilename nvarchar(77) =
            @Family + N'-' + LOWER(REPLACE(CONVERT(nvarchar(36), @StatementId), N'-', N'')) + N'.xml';
        IF @Filename IS NULL OR DATALENGTH(@Filename) <> DATALENGTH(@expectedFilename)
            OR CONVERT(varbinary(max), @Filename) <> CONVERT(varbinary(max), @expectedFilename)
            THROW 51301, 'Invalid artifact filename.', 1;

        DECLARE @familyKey varchar(40) = CONVERT(varchar(40), @Family);
        IF EXISTS (SELECT 1 FROM statement.Artifact WITH (UPDLOCK, HOLDLOCK)
            WHERE StatementId = @StatementId AND Family = @familyKey)
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM statement.Artifact WHERE StatementId = @StatementId AND Family = @familyKey
                AND Profile = CONVERT(varchar(40), @Profile) AND Filename = CONVERT(varchar(77), @Filename)
                AND ByteLength = @ByteLength AND Sha256 = @Sha256 AND Bytes = @Bytes)
                THROW 51302, 'A different artifact is already committed for this statement and format family.', 1;
        END
        ELSE
            INSERT statement.Artifact(StatementId, Family, Profile, Filename, ByteLength, Sha256, Bytes)
            VALUES (@StatementId, @familyKey, @Profile, @Filename, @ByteLength, @Sha256, @Bytes);
        COMMIT;

        SELECT StatementId, Family, Profile, Filename, ByteLength, Sha256, Bytes
        FROM statement.Artifact WHERE StatementId = @StatementId AND Family = @familyKey;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
GRANT SELECT ON statement.Artifact TO AvklareStatementRuntime;
GRANT EXECUTE ON statement.CommitArtifact TO AvklareStatementRuntime;
DENY INSERT, UPDATE, DELETE ON statement.Artifact TO AvklareStatementRuntime;
