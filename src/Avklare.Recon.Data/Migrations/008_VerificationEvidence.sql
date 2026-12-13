CREATE SCHEMA verification AUTHORIZATION dbo;
GO
CREATE ROLE AvklareVerificationRuntime;
GO
CREATE TYPE verification.PayloadInput AS TABLE
(
    Ordinal int NOT NULL PRIMARY KEY,
    Kind varchar(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ByteLength int NOT NULL,
    Sha256 varbinary(32) NOT NULL,
    Bytes varbinary(max) NOT NULL
);
GO
CREATE TABLE verification.Publication
(
    OperationId uniqueidentifier NOT NULL PRIMARY KEY,
    ParentId uniqueidentifier NULL REFERENCES verification.Publication(OperationId),
    Manifest nvarchar(max) NOT NULL,
    ManifestSha256 binary(32) NOT NULL,
    PublishedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
    CHECK (DATALENGTH(Manifest) BETWEEN 2 AND 2097152 AND ISJSON(Manifest) = 1
        AND HASHBYTES('SHA2_256', CONVERT(varbinary(max), Manifest)) = ManifestSha256)
);
CREATE TABLE verification.Payload
(
    OperationId uniqueidentifier NOT NULL REFERENCES verification.Publication(OperationId),
    Ordinal int NOT NULL CHECK (Ordinal BETWEEN 1 AND 180),
    Kind varchar(12) COLLATE Latin1_General_100_BIN2 NOT NULL CHECK (Kind IN ('response', 'report', 'replay')),
    ByteLength int NOT NULL CHECK (ByteLength BETWEEN 1 AND 2097152),
    Sha256 binary(32) NOT NULL,
    Bytes varbinary(max) NOT NULL,
    PRIMARY KEY (OperationId, Ordinal),
    CHECK (DATALENGTH(Bytes) = ByteLength AND HASHBYTES('SHA2_256', Bytes) = Sha256)
);
GO
CREATE PROCEDURE verification.Publish
    @OperationId uniqueidentifier, @Manifest nvarchar(max), @ManifestSha256 varbinary(max),
    @Payloads verification.PayloadInput READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @OperationId IS NULL OR @OperationId = '00000000-0000-0000-0000-000000000000'
        OR @Manifest IS NULL OR DATALENGTH(@Manifest) NOT BETWEEN 2 AND 2097152 OR ISJSON(@Manifest) <> 1
        OR @ManifestSha256 IS NULL OR DATALENGTH(@ManifestSha256) <> 32
        OR HASHBYTES('SHA2_256', CONVERT(varbinary(max), @Manifest)) <> @ManifestSha256
        THROW 51400, 'Invalid verification operation or manifest digest.', 1;

    DECLARE @shape TABLE ([Key] nvarchar(128) COLLATE Latin1_General_100_BIN2, [Type] int);
    INSERT @shape SELECT [key], [type] FROM OPENJSON(@Manifest);
    IF EXISTS (SELECT 1 FROM @shape GROUP BY [Key] HAVING COUNT(*) > 1)
        OR EXISTS (
            SELECT k, t FROM (VALUES ('version',2),('operationId',1),('session',1),('networkId',2),
                ('first',2),('last',2),('policy',1),('trust',1),('outcome',1),('coverage',1),
                ('accounts',4),('endpoints',4),('files',4),('toolchain',5),('startedUtc',1),('finishedUtc',1)) required(k,t)
            EXCEPT SELECT [Key], [Type] FROM @shape)
        THROW 51400, 'Invalid verification manifest structure.', 1;

    DECLARE @first bigint = TRY_CONVERT(bigint, JSON_VALUE(@Manifest, '$.first')),
        @last bigint = TRY_CONVERT(bigint, JSON_VALUE(@Manifest, '$.last')),
        @parent uniqueidentifier = TRY_CONVERT(uniqueidentifier, JSON_VALUE(@Manifest, '$.parentId')),
        @trust nvarchar(4000) = JSON_VALUE(@Manifest, '$.trust'),
        @outcome nvarchar(4000) = JSON_VALUE(@Manifest, '$.outcome'),
        @coverage nvarchar(4000) = JSON_VALUE(@Manifest, '$.coverage'),
        @policy nvarchar(4000) = JSON_VALUE(@Manifest, '$.policy'),
        @start datetimeoffset = TRY_CONVERT(datetimeoffset, JSON_VALUE(@Manifest, '$.startedUtc')),
        @end datetimeoffset = TRY_CONVERT(datetimeoffset, JSON_VALUE(@Manifest, '$.finishedUtc'));
    IF JSON_VALUE(@Manifest, '$.version') <> '1' OR JSON_VALUE(@Manifest, '$.networkId') <> '1'
        OR DATALENGTH(JSON_VALUE(@Manifest, '$.operationId')) <> 72
        OR ISNULL(TRY_CONVERT(uniqueidentifier, JSON_VALUE(@Manifest, '$.operationId')),
            '00000000-0000-0000-0000-000000000000') <> @OperationId
        OR DATALENGTH(JSON_VALUE(@Manifest, '$.session')) <> 72
        OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@Manifest, '$.session')) IS NULL
        OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@Manifest, '$.session')) <> @OperationId
        OR @first IS NULL OR @last IS NULL OR @first < 2 OR @last > 4294967295
        OR @last < @first OR @last - @first >= 32
        OR @start IS NULL OR @end IS NULL OR @end < @start
        OR DATEPART(TZOFFSET, @start) <> 0 OR DATEPART(TZOFFSET, @end) <> 0
        OR @outcome IS NULL OR @trust IS NULL OR @coverage IS NULL OR @policy IS NULL
        OR DATALENGTH(@outcome) <> 2 * LEN(@outcome) OR DATALENGTH(@trust) <> 2 * LEN(@trust)
        OR DATALENGTH(@coverage) <> 2 * LEN(@coverage) OR DATALENGTH(@policy) <> 2 * LEN(@policy)
        OR @outcome COLLATE Latin1_General_100_BIN2 NOT IN ('completed', 'failed')
        OR @trust COLLATE Latin1_General_100_BIN2 NOT IN ('attested','uncorroborated','corroborated')
        OR @coverage COLLATE Latin1_General_100_BIN2 NOT IN ('unknown','incomplete','complete')
        OR @policy COLLATE Latin1_General_100_BIN2 NOT IN ('xrpl-testnet-v1','deterministic-test-v1')
        OR (@outcome = 'completed' AND @trust = 'uncorroborated')
        OR (@outcome = 'failed' AND JSON_VALUE(@Manifest,'$.failure') IS NULL)
        OR (@outcome = 'failed' AND @coverage = 'complete')
        OR (@coverage = 'complete' AND @trust <> 'corroborated')
        OR (@trust = 'corroborated' AND @policy = 'xrpl-testnet-v1')
        OR @parent = @OperationId
        OR (JSON_VALUE(@Manifest,'$.parentId') IS NOT NULL AND (@parent IS NULL OR DATALENGTH(JSON_VALUE(@Manifest,'$.parentId')) <> 72))
        OR EXISTS (SELECT 1 FROM @shape WHERE [Key] = 'parentId' AND [Type] NOT IN (0,1))
        THROW 51400, 'Invalid verification scope, outcome or policy.', 1;

    IF (SELECT COUNT(*) FROM OPENJSON(@Manifest,'$.accounts')) NOT BETWEEN 1 AND 16
        OR EXISTS (SELECT 1 FROM OPENJSON(@Manifest,'$.accounts') WHERE [type] <> 1 OR DATALENGTH([value]) NOT BETWEEN 50 AND 70)
        OR EXISTS (SELECT 1 FROM OPENJSON(@Manifest,'$.accounts')
            GROUP BY [value] COLLATE Latin1_General_100_BIN2 HAVING COUNT(*) > 1)
        OR (SELECT COUNT(*) FROM OPENJSON(@Manifest,'$.endpoints')) NOT BETWEEN 1 AND 2
        OR (@trust = 'corroborated' AND (SELECT COUNT(*) FROM OPENJSON(@Manifest,'$.endpoints')) <> 2)
        OR EXISTS (SELECT 1 FROM OPENJSON(@Manifest,'$.endpoints') WHERE [type] <> 5)
        OR EXISTS (SELECT 1 FROM OPENJSON(@Manifest,'$.endpoints')
            WHERE DATALENGTH(JSON_VALUE([value],'$.endpoint')) NOT BETWEEN 2 AND 512
                OR JSON_VALUE([value],'$.endpoint') IS NULL OR JSON_VALUE([value],'$.session') IS NULL)
        OR (SELECT COUNT(*) FROM @Payloads) NOT BETWEEN 1 AND 180
        OR EXISTS (SELECT 1 FROM @Payloads WHERE Ordinal NOT BETWEEN 1 AND 180
            OR Kind NOT IN ('response','report','replay') OR ByteLength NOT BETWEEN 1 AND 2097152
            OR DATALENGTH(Bytes) <> ByteLength OR DATALENGTH(Sha256) <> 32 OR HASHBYTES('SHA2_256', Bytes) <> Sha256)
        OR EXISTS (SELECT 1 FROM @Payloads GROUP BY Kind HAVING
            SUM(CONVERT(bigint, ByteLength)) > CASE Kind WHEN 'response' THEN 16777216
                WHEN 'report' THEN 4194304 ELSE 4194304 END)
        THROW 51400, 'Invalid evidence counts, payload byte budget or payload digest.', 1;

    IF @policy = 'xrpl-testnet-v1' AND (
        EXISTS (SELECT 1 FROM OPENJSON(@Manifest,'$.endpoints') WHERE JSON_VALUE([value],'$.endpoint')
                COLLATE Latin1_General_100_BIN2 NOT IN ('https://s.altnet.rippletest.net:51234/',
                    'https://testnet.honeycluster.io/', 'https://testnet.xrpl-labs.com/'))
        OR NULLIF(JSON_VALUE(@Manifest,'$.toolchain.build'),'') IS NULL
        OR NULLIF(JSON_VALUE(@Manifest,'$.toolchain.codec'),'') IS NULL
        OR NULLIF(JSON_VALUE(@Manifest,'$.toolchain.model'),'') IS NULL
        OR ISNULL(DATALENGTH(JSON_VALUE(@Manifest,'$.toolchain.classifier')), 0) <> 128
        OR TRY_CONVERT(varbinary(32), JSON_VALUE(@Manifest,'$.toolchain.classifier'),2) IS NULL
        OR ISNULL(DATALENGTH(JSON_VALUE(@Manifest,'$.toolchain.dependencyLock')), 0) <> 128
        OR TRY_CONVERT(varbinary(32), JSON_VALUE(@Manifest,'$.toolchain.dependencyLock'),2) IS NULL)
        THROW 51400, 'Invalid public Testnet endpoint or toolchain provenance.', 1;

    DECLARE @refs TABLE (Ordinal int NULL, Kind nvarchar(4000) COLLATE Latin1_General_100_BIN2 NULL,
        ByteLength int NULL, Sha256 varbinary(32) NULL, Name nvarchar(4000) COLLATE Latin1_General_100_BIN2 NULL);
    INSERT @refs
        SELECT TRY_CONVERT(int,JSON_VALUE([value],'$.ordinal')), JSON_VALUE([value],'$.kind'),
            TRY_CONVERT(int,JSON_VALUE([value],'$.byteLength')),
            CASE WHEN DATALENGTH(JSON_VALUE([value],'$.sha256')) = 128
                THEN TRY_CONVERT(varbinary(32),JSON_VALUE([value],'$.sha256'),2) END, JSON_VALUE([value],'$.name')
        FROM OPENJSON(@Manifest,'$.files') WHERE [type] = 5;
    IF (SELECT COUNT(*) FROM OPENJSON(@Manifest,'$.files')) <> (SELECT COUNT(*) FROM @Payloads)
        OR (SELECT COUNT(*) FROM @refs) <> (SELECT COUNT(*) FROM @Payloads)
        OR (SELECT MAX(Ordinal) FROM @Payloads) <> (SELECT COUNT(*) FROM @Payloads)
        OR EXISTS (SELECT 1 FROM @refs WHERE Name IS NULL OR DATALENGTH(Name) NOT BETWEEN 2 AND 256
            OR DATALENGTH(Kind) <> 2 * LEN(Kind) OR Name LIKE '%..%' OR Name LIKE '%%')
        OR EXISTS (SELECT 1 FROM @refs GROUP BY Name HAVING COUNT(*) > 1)
        OR (@policy = 'xrpl-testnet-v1' AND EXISTS (
            SELECT CONCAT(TRY_CONVERT(int,[key])+1,'/report.json') FROM OPENJSON(@Manifest,'$.endpoints')
            EXCEPT SELECT Name FROM @refs WHERE Kind = 'report'))
        OR (@outcome = 'completed' AND
            ((SELECT COUNT(*) FROM @Payloads WHERE Kind = 'report') <> (SELECT COUNT(*) FROM OPENJSON(@Manifest,'$.endpoints'))
            OR NOT EXISTS (SELECT 1 FROM @Payloads WHERE Kind = 'response')
            OR NOT EXISTS (SELECT 1 FROM @Payloads WHERE Kind = 'replay')))
        OR EXISTS (SELECT 1 FROM @refs GROUP BY Ordinal HAVING COUNT(*) > 1)
        OR EXISTS (SELECT Ordinal,Kind,ByteLength,Sha256 FROM @refs EXCEPT
            SELECT Ordinal,Kind,ByteLength,Sha256 FROM @Payloads)
        THROW 51400, 'Manifest references do not match the supplied payloads.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        IF EXISTS (SELECT 1 FROM verification.Publication WITH (UPDLOCK,HOLDLOCK) WHERE OperationId = @OperationId)
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM verification.Publication WHERE OperationId = @OperationId
                    AND DATALENGTH(Manifest) = DATALENGTH(@Manifest) AND ManifestSha256 = @ManifestSha256
                    AND CONVERT(varbinary(max), Manifest) = CONVERT(varbinary(max), @Manifest))
                OR (SELECT COUNT(*) FROM verification.Payload WHERE OperationId = @OperationId) <> (SELECT COUNT(*) FROM @Payloads)
                OR EXISTS (SELECT Ordinal,Kind,ByteLength,Sha256,Bytes FROM @Payloads EXCEPT
                    SELECT Ordinal,Kind,ByteLength,Sha256,Bytes FROM verification.Payload WHERE OperationId = @OperationId)
                THROW 51401, 'Conflicting verification operation identity.', 1;
        END
        ELSE
        BEGIN
            INSERT verification.Publication(OperationId,ParentId,Manifest,ManifestSha256)
                VALUES (@OperationId,@parent,@Manifest,@ManifestSha256);
            INSERT verification.Payload(OperationId,Ordinal,Kind,ByteLength,Sha256,Bytes)
                SELECT @OperationId,Ordinal,Kind,ByteLength,Sha256,Bytes FROM @Payloads;
        END;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE verification.ReadPublication @OperationId uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Manifest,ManifestSha256 FROM verification.Publication WHERE OperationId = @OperationId;
    SELECT Ordinal,Kind,ByteLength,Sha256,Bytes FROM verification.Payload WHERE OperationId = @OperationId ORDER BY Ordinal;
END;
GO
CREATE TRIGGER verification.PublicationImmutable ON verification.Publication AFTER UPDATE, DELETE AS
BEGIN
    IF EXISTS (SELECT 1 FROM deleted) THROW 51402, 'Finalized verification publications are immutable.', 1;
END;
GO
CREATE TRIGGER verification.PayloadImmutable ON verification.Payload AFTER UPDATE, DELETE AS
BEGIN
    IF EXISTS (SELECT 1 FROM deleted) THROW 51402, 'Finalized verification payloads are immutable.', 1;
END;
GO
GRANT EXECUTE ON verification.Publish TO AvklareVerificationRuntime;
GRANT EXECUTE ON verification.ReadPublication TO AvklareVerificationRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::verification.PayloadInput TO AvklareVerificationRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::verification TO AvklareVerificationRuntime;
