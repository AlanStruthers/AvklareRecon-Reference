CREATE TABLE dbo.AvklareDeploymentJournal
(
    ScriptName nvarchar(512) NOT NULL PRIMARY KEY,
    Ordinal int NOT NULL UNIQUE,
    Sha256 binary(32) NOT NULL,
    AppliedAtUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE TABLE dbo.AvklareDeploymentRelease
(
    Stream nvarchar(128) NOT NULL PRIMARY KEY,
    Version int NOT NULL,
    ManifestHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CatalogHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL
);
