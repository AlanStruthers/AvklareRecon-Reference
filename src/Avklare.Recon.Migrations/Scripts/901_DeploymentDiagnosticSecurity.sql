-- Additive deployment security boundary. Never rewrite v14/v15 resources or receipts.
CREATE ROLE AvklareDiagnosticRuntime AUTHORIZATION dbo;
GRANT VIEW DEFINITION TO AvklareDiagnosticRuntime;
GRANT SELECT ON SCHEMA::capture TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.StartRun TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.AppendPage TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.PostRecord TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.FinalizeRun TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.FailRun TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON capture.SaveReconciliation TO AvklareDiagnosticRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.RecordKeys TO AvklareDiagnosticRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.Intervals TO AvklareDiagnosticRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.Movements TO AvklareDiagnosticRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.BalanceObservations TO AvklareDiagnosticRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::verification.PayloadInput TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON verification.Publish TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON verification.ReadPublication TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON binding.ReadCapture TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON binding.Publish TO AvklareDiagnosticRuntime;
GRANT EXECUTE ON binding.PublishCaptureDiagnostic TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::capture TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::verification TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::binding TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::statement TO AvklareDiagnosticRuntime;
DENY EXECUTE ON SCHEMA::statement TO AvklareDiagnosticRuntime;
DENY EXECUTE ON binding.PublishCore TO AvklareDiagnosticRuntime;
DENY EXECUTE ON binding.PublishReverification TO AvklareDiagnosticRuntime;
DENY EXECUTE ON binding.IssueFixture TO AvklareDiagnosticRuntime;
GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON dbo.AvklareDeploymentRelease TO AvklareDiagnosticRuntime;
DENY SELECT, INSERT, UPDATE, DELETE ON dbo.AvklareDeploymentJournal TO AvklareDiagnosticRuntime;

CREATE TABLE dbo.AvklareDeploymentSecurityHistory
(
    Version int NOT NULL PRIMARY KEY,
    ManifestHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CatalogHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ContractHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL
);
GRANT SELECT ON dbo.AvklareDeploymentSecurityHistory TO AvklareDiagnosticRuntime;
DENY INSERT, UPDATE, DELETE ON dbo.AvklareDeploymentSecurityHistory TO AvklareDiagnosticRuntime,
    AvklareCaptureRuntime, AvklareVerificationRuntime, AvklareBindingRuntime, AvklareStatementRuntime;
