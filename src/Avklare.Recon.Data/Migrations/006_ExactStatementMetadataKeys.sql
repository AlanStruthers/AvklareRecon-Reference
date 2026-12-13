-- SQL Server pads binary equality with zeros. Exact decoded key length prevents NUL aliases.
CREATE FUNCTION statement.HasExactMetadataKeys(@metadata nvarchar(max))
RETURNS bit
AS
BEGIN
    IF @metadata IS NULL OR ISJSON(@metadata) <> 1 RETURN 0;
    IF EXISTS
    (
        SELECT 1 FROM OPENJSON(@metadata) j
        WHERE NOT EXISTS
        (
            SELECT 1 FROM (VALUES
                (N'StartEvidence'), (N'EndEvidence'), (N'AccountName'), (N'AccountCode'),
                (N'AssetCode'), (N'Version'), (N'DecimalPlaces'), (N'ReplacementReason')
            ) p(Name)
            WHERE DATALENGTH(j.[key]) = DATALENGTH(p.Name)
                AND CONVERT(varbinary(8000), j.[key]) = CONVERT(varbinary(8000), p.Name)
        )
    ) RETURN 0;
    RETURN 1;
END;
GO
-- Grandfather historical rows. Enforce the constraint for every new snapshot.
ALTER TABLE statement.Snapshot WITH NOCHECK ADD CONSTRAINT CK_Statement_ExactMetadataKeys
    CHECK (statement.HasExactMetadataKeys(Metadata) = 1);
