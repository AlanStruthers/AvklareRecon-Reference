using Avklare.Recon.Data;
using Avklare.Recon.Migrations;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class IdentitySecurityTests(WebFixture fixture)
{
    [Fact]
    public async Task SupportedStoreOperationsHaveOnlyTheReviewedDmlAndReads()
    {
        _=fixture.Factory;
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var expected=new[]{
            "AspNetUsers|SELECT","AspNetUsers|INSERT","AspNetUsers|UPDATE",
            "AspNetUserRoles|SELECT","AspNetUserRoles|INSERT","AspNetUserRoles|DELETE",
            "AspNetUserTokens|SELECT","AspNetUserTokens|INSERT","AspNetUserTokens|UPDATE",
            "AspNetRoles|SELECT","AspNetUserClaims|SELECT","AspNetRoleClaims|SELECT"};
        var actual=await admin.QueryAsync<string>("""
            SELECT CONCAT(OBJECT_NAME(major_id),'|',permission_name) FROM sys.database_permissions
            WHERE grantee_principal_id=USER_ID('AvklareIdentityRuntime') AND class=1
             AND OBJECT_SCHEMA_NAME(major_id)='identity' AND permission_name IN('SELECT','INSERT','UPDATE','DELETE') AND state='G'
            """);
        Assert.Equal(expected.Order(),actual.Order());
        Assert.Equal(DeploymentSecurity.V17ReleaseHash,SqlFoundation.Manifest.ReleaseHash(17));
        Assert.NotEqual(DeploymentSecurity.ContractHash(17),DeploymentSecurity.ContractHash(18));
    }
    [Theory]
    [InlineData("GRANT CREATE TABLE TO AvklareIdentityRuntime","REVOKE CREATE TABLE FROM AvklareIdentityRuntime")]
    [InlineData("ALTER ROLE db_datareader ADD MEMBER AvklareIdentityRuntime","ALTER ROLE db_datareader DROP MEMBER AvklareIdentityRuntime")]
    [InlineData("ALTER TABLE [identity].AspNetUsers ADD Unexpected int NULL","ALTER TABLE [identity].AspNetUsers DROP COLUMN Unexpected")]
    [InlineData("CREATE INDEX Unexpected ON [identity].AspNetUsers(DisplayName)","DROP INDEX Unexpected ON [identity].AspNetUsers")]
    [InlineData("GRANT UPDATE ON [identity].AspNetRoles TO AvklareIdentityRuntime","REVOKE UPDATE ON [identity].AspNetRoles FROM AvklareIdentityRuntime")]
    [InlineData("GRANT UPDATE ON [identity].SecurityEvent TO AvklareIdentityRuntime","REVOKE UPDATE ON [identity].SecurityEvent FROM AvklareIdentityRuntime")]
    [InlineData("GRANT DELETE ON [identity].AspNetUsers TO AvklareIdentityRuntime","REVOKE DELETE ON [identity].AspNetUsers FROM AvklareIdentityRuntime")]
    [InlineData("GRANT DELETE ON [identity].AspNetUserTokens TO AvklareIdentityRuntime","REVOKE DELETE ON [identity].AspNetUserTokens FROM AvklareIdentityRuntime")]
    [InlineData("GRANT UPDATE ON [identity].AspNetUserRoles TO AvklareIdentityRuntime","REVOKE UPDATE ON [identity].AspNetUserRoles FROM AvklareIdentityRuntime")]
    [InlineData("GRANT SELECT ON [identity].AspNetUserLogins TO AvklareIdentityRuntime","REVOKE SELECT ON [identity].AspNetUserLogins FROM AvklareIdentityRuntime")]
    [InlineData("GRANT SELECT ON [identity].SecurityEvent TO AvklareIdentityRuntime","REVOKE SELECT ON [identity].SecurityEvent FROM AvklareIdentityRuntime")]
    [InlineData("DENY UPDATE TO public","REVOKE UPDATE FROM public")]
    [InlineData("CREATE SEQUENCE [identity].Unexpected AS bigint START WITH 1","DROP SEQUENCE [identity].Unexpected")]
    [InlineData("UPDATE [identity].AspNetRoles SET Name='Altered' WHERE Id='Viewer'","UPDATE [identity].AspNetRoles SET Name='Viewer' WHERE Id='Viewer'")]
    public async Task DriftAndElevatedOrMissingAuthorityFailClosed(string arrange,string restore)
    {
        _=fixture.Factory;
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync(arrange);
        try
        {
            await using var runtime=SqlFoundation.Runtime().CreateConnection(); await runtime.OpenAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(()=>SqlFoundation.Runtime().VerifyAsync(runtime));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(SqlFoundation.Migration(SqlFoundation.WebDatabase)).RunAsync());
        }
        finally { await admin.ExecuteAsync(restore); }
    }
    [Fact]
    public async Task MismatchedPrincipalAndReleaseRefuseBeforeAccountQueries()
    {
        await using var runtime=SqlFoundation.Runtime().CreateConnection(); await runtime.OpenAsync();
        var wrong=new IdentityDatabase(SqlFoundation.Connection(SqlFoundation.WebDatabase),
            new("ALGIEBA","ALGIEBA",SqlFoundation.WebDatabase,"unexpected",new string('a',64),true));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>wrong.VerifyAsync(runtime));
        var wrongRelease=new IdentityDatabase(SqlFoundation.Connection(SqlFoundation.WebDatabase),
            new("ALGIEBA","ALGIEBA",SqlFoundation.WebDatabase,SqlFoundation.Principal,new string('a',64),true),
            async(c,t)=>await c.ExecuteAsync(new CommandDefinition("EXECUTE AS USER='Mission015IdentityRuntime'",cancellationToken:t)));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>wrongRelease.VerifyAsync(runtime));
    }
}
