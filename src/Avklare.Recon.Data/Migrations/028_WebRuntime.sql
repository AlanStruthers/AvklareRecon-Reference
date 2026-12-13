IF NOT ((CONVERT(sysname, SERVERPROPERTY('ServerName')) = N'ALGIEBA' AND DB_NAME() = N'AvklareRecon_Test')
    OR (ISNULL(CONVERT(sysname, SESSION_CONTEXT(N'AvklareDeploymentServer')),N'') = CONVERT(sysname, SERVERPROPERTY('ServerName'))
        AND ISNULL(CONVERT(sysname, SESSION_CONTEXT(N'AvklareDeploymentDatabase')),N'') = DB_NAME()
        AND ISNULL(CONVERT(sysname, SESSION_CONTEXT(N'AvklareDeploymentPrincipal')),N'') = USER_NAME()
        AND ISNULL(CONVERT(sysname, SESSION_CONTEXT(N'AvklareDeploymentStream')),N'') = N'avklare-curated-v1'
        AND ISNULL(CONVERT(sysname, SESSION_CONTEXT(N'AvklareDeploymentOperation')),N'') IN (N'Initialize',N'Upgrade')))
    THROW 51800, 'Unexpected Web runtime migration target.', 1;

CREATE ROLE AvklareWebRuntime AUTHORIZATION dbo;
GRANT VIEW DEFINITION ON SCHEMA::[identity] TO AvklareWebRuntime;
GRANT VIEW DEFINITION ON SCHEMA::portfolio TO AvklareWebRuntime;
GRANT VIEW DEFINITION ON SCHEMA::opening TO AvklareWebRuntime;
GRANT SELECT, INSERT, UPDATE ON [identity].AspNetUsers TO AvklareWebRuntime;
GRANT SELECT, INSERT, UPDATE ON [identity].AspNetUserTokens TO AvklareWebRuntime;
GRANT SELECT, INSERT, DELETE ON [identity].AspNetUserRoles TO AvklareWebRuntime;
GRANT SELECT ON [identity].AspNetRoles TO AvklareWebRuntime;
GRANT SELECT ON [identity].AspNetUserClaims TO AvklareWebRuntime;
GRANT SELECT ON [identity].AspNetRoleClaims TO AvklareWebRuntime;
GRANT EXECUTE ON [identity].AppendSecurityEvent TO AvklareWebRuntime;
GRANT EXECUTE ON [identity].LockAdministration TO AvklareWebRuntime;
GRANT EXECUTE ON portfolio.ReadPortfolio TO AvklareWebRuntime;
GRANT EXECUTE ON portfolio.Mutate TO AvklareWebRuntime;
GRANT EXECUTE ON opening.Owner TO AvklareWebRuntime;
IF OBJECT_ID('dbo.AvklareDeploymentRelease', 'U') IS NOT NULL
    GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareWebRuntime;
