GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareCaptureRuntime, AvklareVerificationRuntime, AvklareBindingRuntime;
DENY INSERT, UPDATE, DELETE ON dbo.AvklareDeploymentRelease TO AvklareCaptureRuntime, AvklareVerificationRuntime, AvklareBindingRuntime, AvklareStatementRuntime;
DENY SELECT, INSERT, UPDATE, DELETE ON dbo.AvklareDeploymentJournal TO AvklareCaptureRuntime, AvklareVerificationRuntime, AvklareBindingRuntime, AvklareStatementRuntime;
