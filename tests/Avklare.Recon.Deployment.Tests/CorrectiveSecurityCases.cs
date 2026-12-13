using System.Text.Json;
using Avklare.Recon.Data;
using Avklare.Recon.Migrations;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Avklare.Recon.Deployment.Tests;

internal static class CorrectiveSecurityCases
{
    private static readonly List<string> Passed = [];
    private static DeploymentAuthorization Auth(MigrationManifest manifest,string principal="dbo",DeploymentOperation operation=DeploymentOperation.Upgrade) =>
        new("ALGIEBA","ALGIEBA","AvklareRecon_DeploymentTest",principal,DeploymentAuthorization.CuratedStream,
            operation,DeploymentMode.LocalValidation,manifest.ReleaseHash(28),28);
    private static DeploymentDatabase Database(MigrationManifest manifest,string principal="dbo",DeploymentOperation operation=DeploymentOperation.Upgrade) =>
        new(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL_TEST")!,Auth(manifest,principal,operation),
            principal=="dbo" ? null : async (c,t)=>await c.ExecuteAsync(new CommandDefinition(
                "EXECUTE AS USER="+Quote(principal),cancellationToken:t)));
    private static string Quote(string identifier)=>"'"+identifier.Replace("'","''",StringComparison.Ordinal)+"'";

    public static async Task BeforeUpgradeAsync(SqlConnection admin,MigrationManifest manifest,DeploymentDatabase migration,ITestOutputHelper output)
    {
        await DeploymentSecurity.RequireMigrationPermissionsAsync(admin,CancellationToken.None);
        var version=await admin.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease");
        Assert.True(version is 15 or 16 or 17 or 18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28);
        await DeploymentSecurity.ValidateManagedAsync(admin,version);
        await Probe(admin,"v15/v16 control-column drift","ALTER TABLE dbo.AvklareDeploymentJournal ADD Mission014V16Drift int NULL",
            "ALTER TABLE dbo.AvklareDeploymentJournal DROP COLUMN Mission014V16Drift",()=>new MigrationRunner(migration).RunAsync());
        await Probe(admin,"database grant on managed role","GRANT CREATE TABLE TO AvklareBindingRuntime",
            "REVOKE CREATE TABLE FROM AvklareBindingRuntime",()=>new MigrationRunner(migration).RunAsync());
        await Probe(admin,"managed role inherits fixed reader","ALTER ROLE db_datareader ADD MEMBER AvklareBindingRuntime",
            "ALTER ROLE db_datareader DROP MEMBER AvklareBindingRuntime",()=>new MigrationRunner(migration).RunAsync());
        await admin.ExecuteAsync("IF USER_ID('Mission014V16BlindMigration') IS NULL CREATE USER Mission014V16BlindMigration WITHOUT LOGIN; GRANT CONTROL TO Mission014V16BlindMigration; DENY VIEW DEFINITION TO Mission014V16BlindMigration;");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(Database(manifest,"Mission014V16BlindMigration")).RunAsync());
            Passed.Add("CONTROL without catalog visibility rejected before migration inventory");
        }
        finally { await admin.ExecuteAsync("DROP USER Mission014V16BlindMigration"); }
        await admin.ExecuteAsync("IF USER_ID('Mission014V16ReadOnlyMigration') IS NULL CREATE USER Mission014V16ReadOnlyMigration WITHOUT LOGIN; GRANT VIEW DEFINITION TO Mission014V16ReadOnlyMigration;");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(Database(manifest,"Mission014V16ReadOnlyMigration")).RunAsync());
            Passed.Add("Visible catalog without migration authority rejected");
        }
        finally { await admin.ExecuteAsync("DROP USER Mission014V16ReadOnlyMigration"); }
        await admin.ExecuteAsync("CREATE USER Mission014V16DeniedDdlMigration WITHOUT LOGIN; GRANT CONTROL TO Mission014V16DeniedDdlMigration; DENY CREATE TABLE TO Mission014V16DeniedDdlMigration;");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(Database(manifest,"Mission014V16DeniedDdlMigration")).RunAsync());
            Passed.Add("CONTROL with explicit DDL denial rejected before inventory");
        }
        finally { await admin.ExecuteAsync("DROP USER Mission014V16DeniedDdlMigration"); }
        if (version==15)
        {
            // This must be rejected by source expectations even if the saved application hash agrees.
            await Probe(admin,"v15 control permission drift","GRANT SELECT ON dbo.AvklareDeploymentJournal TO AvklareBindingRuntime",
                "DENY SELECT ON dbo.AvklareDeploymentJournal TO AvklareBindingRuntime",()=>new MigrationRunner(migration).RunAsync());
            await Assert.ThrowsAsync<InjectedRollback>(()=>new MigrationRunner(migration).RunAsync(manifest,
                ordinal=>ordinal==17 ? throw new InjectedRollback() : Task.CompletedTask));
            Assert.Null(await admin.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.AvklareDeploymentSecurityHistory')"));
            Assert.Null(await admin.ExecuteScalarAsync<int?>("SELECT USER_ID('AvklareDiagnosticRuntime')"));
            Assert.Equal(17,await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AvklareDeploymentJournal"));
            Assert.Equal(15,await admin.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
            Passed.Add("v15 independently validated; injected v16 resource rollback preserves all v15 receipts and marker");
        }
        output.WriteLine($"Corrective pre-upgrade checks complete on v{version}: {Passed.Count} scenarios.");
        Save();
    }

    public static async Task AfterUpgradeAsync(SqlConnection admin,MigrationManifest manifest,ITestOutputHelper output)
    {
        var runtime=Database(manifest,"Mission014V16Runtime",DeploymentOperation.Runtime);
        var migration=Database(manifest);
        await using (var valid=await runtime.OpenAsync())
        {
            var runtimeInventory=await DeploymentSecurity.ValidateManagedAsync(valid,28);
            var administrativeInventory=await DeploymentSecurity.ValidateManagedAsync(admin,28);
            Assert.Equal(administrativeInventory.Permissions,runtimeInventory.Permissions);
            Passed.Add("Runtime metadata inventory equals complete administrative inventory");
        }
        foreach (var role in new[] { "db_datareader","db_datawriter","AvklareStatementRuntime","db_owner","db_ddladmin","db_securityadmin" })
            await Probe(admin,"runtime elevated role "+role,$"ALTER ROLE {role} ADD MEMBER Mission014V16Runtime",
                $"ALTER ROLE {role} DROP MEMBER Mission014V16Runtime",()=>runtime.OpenAsync());
        foreach (var permission in new[] { "SELECT","CREATE TABLE","EXECUTE","ALTER ANY ROLE","CONTROL" })
            await Probe(admin,"runtime direct database "+permission,$"GRANT {permission} TO Mission014V16Runtime",
                $"REVOKE {permission} FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"runtime user impersonation","GRANT IMPERSONATE ON USER::Mission014Runtime TO Mission014V16Runtime",
            "REVOKE IMPERSONATE ON USER::Mission014Runtime FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"column-level financial DML exception","GRANT UPDATE ON OBJECT::capture.Network(SourceKey) TO Mission014V16Runtime",
            "REVOKE UPDATE ON OBJECT::capture.Network(SourceKey) FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"runtime internal core grant","GRANT EXECUTE ON binding.PublishCore TO Mission014V16Runtime",
            "REVOKE EXECUTE ON binding.PublishCore FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"runtime fixture issuance grant","GRANT EXECUTE ON binding.IssueFixture TO Mission014V16Runtime",
            "REVOKE EXECUTE ON binding.IssueFixture FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"runtime deployment-control grant","GRANT UPDATE ON dbo.AvklareDeploymentRelease TO Mission014V16Runtime",
            "REVOKE UPDATE ON dbo.AvklareDeploymentRelease FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"runtime hidden catalog","DENY VIEW DEFINITION TO Mission014V16Runtime",
            "REVOKE VIEW DEFINITION FROM Mission014V16Runtime",()=>runtime.OpenAsync());
        await Probe(admin,"managed control DENY removed","REVOKE SELECT ON dbo.AvklareDeploymentJournal FROM AvklareDiagnosticRuntime",
            "DENY SELECT ON dbo.AvklareDeploymentJournal TO AvklareDiagnosticRuntime",()=>new MigrationRunner(migration).RunAsync());
        await Probe(admin,"managed security-history column drift","ALTER TABLE dbo.AvklareDeploymentSecurityHistory ADD Mission014V16Drift int NULL",
            "ALTER TABLE dbo.AvklareDeploymentSecurityHistory DROP COLUMN Mission014V16Drift",()=>new MigrationRunner(migration).RunAsync());
        await Probe(admin,"duplicate control index rejected as a multiset difference",
            "CREATE UNIQUE NONCLUSTERED INDEX Mission014V16ExtraOrdinal ON dbo.AvklareDeploymentJournal(Ordinal)",
            "DROP INDEX Mission014V16ExtraOrdinal ON dbo.AvklareDeploymentJournal",()=>new MigrationRunner(migration).RunAsync());
        await Probe(admin,"independent application expectation rejects column drift without reading a saved release hash",
            "ALTER TABLE capture.Network ADD Mission014V16Independent int NULL",
            "ALTER TABLE capture.Network DROP COLUMN Mission014V16Independent",
            ()=>ApplicationSourceContract.ValidateAsync(admin,manifest,16,null,CancellationToken.None));
        await Probe(admin,"runtime owns schema","CREATE SCHEMA Mission014V16Owned AUTHORIZATION Mission014V16Runtime",
            "DROP SCHEMA Mission014V16Owned",()=>runtime.OpenAsync());
        await admin.ExecuteAsync("CREATE TABLE dbo.Mission014V16Owned(Id int); ALTER AUTHORIZATION ON OBJECT::dbo.Mission014V16Owned TO Mission014V16Runtime;");
        try { await Assert.ThrowsAsync<InvalidOperationException>(()=>runtime.OpenAsync()); Passed.Add("runtime object ownership rejected"); }
        finally { await admin.ExecuteAsync("DROP TABLE dbo.Mission014V16Owned"); }
        await admin.ExecuteAsync("CREATE ROLE Mission014V16Parent; ALTER ROLE db_datawriter ADD MEMBER Mission014V16Parent; ALTER ROLE Mission014V16Parent ADD MEMBER Mission014V16Runtime;");
        try { await Assert.ThrowsAsync<InvalidOperationException>(()=>runtime.OpenAsync()); Passed.Add("runtime inherited custom/fixed role rejected"); }
        finally { await admin.ExecuteAsync("ALTER ROLE Mission014V16Parent DROP MEMBER Mission014V16Runtime; ALTER ROLE db_datawriter DROP MEMBER Mission014V16Parent; DROP ROLE Mission014V16Parent;"); }
        await admin.ExecuteAsync("CREATE ROLE Mission014V16Owned AUTHORIZATION Mission014V16Runtime;");
        try { await Assert.ThrowsAsync<InvalidOperationException>(()=>runtime.OpenAsync()); Passed.Add("runtime principal ownership rejected"); }
        finally { await admin.ExecuteAsync("DROP ROLE Mission014V16Owned"); }
        await Probe(admin,"managed diagnostic role inherits fixed writer","ALTER ROLE db_datawriter ADD MEMBER AvklareDiagnosticRuntime",
            "ALTER ROLE db_datawriter DROP MEMBER AvklareDiagnosticRuntime",()=>new MigrationRunner(migration).RunAsync());
        await admin.ExecuteAsync("CREATE USER Mission014V16ControlProbe WITHOUT LOGIN; GRANT SELECT ON dbo.AvklareDeploymentJournal TO Mission014V16ControlProbe;");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>runtime.OpenAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(migration).RunAsync());
            Passed.Add("Unexpected control grant to another principal detected with complete runtime/admin visibility");
        }
        finally { await admin.ExecuteAsync("DROP USER Mission014V16ControlProbe"); }
        await admin.ExecuteAsync("CREATE ROLE Mission014V16Unrelated; GRANT CREATE TABLE TO Mission014V16Unrelated;");
        try
        {
            await using var valid=await runtime.OpenAsync();
            Assert.Empty((await new MigrationRunner(migration).RunAsync()).Executed);
            Passed.Add("Unrelated operator role/grant excluded from immutable deployment controls");
        }
        finally { await admin.ExecuteAsync("DROP ROLE Mission014V16Unrelated"); }
        // New legitimate operator membership is accepted without changing an immutable fingerprint.
        await admin.ExecuteAsync("CREATE USER Mission014V16SecondRuntime WITHOUT LOGIN; ALTER ROLE AvklareDiagnosticRuntime ADD MEMBER Mission014V16SecondRuntime;");
        try
        {
            await using var second=await Database(manifest,"Mission014V16SecondRuntime",DeploymentOperation.Runtime).OpenAsync();
            Assert.Empty((await new MigrationRunner(migration).RunAsync()).Executed);
            Passed.Add("Legitimate operator-provisioned membership accepted without recertifying controls");
        }
        finally { await admin.ExecuteAsync("DROP USER Mission014V16SecondRuntime"); }
        Assert.Empty((await new MigrationRunner(migration).RunAsync()).Executed);
        var inventory=await DeploymentSecurity.ValidateManagedAsync(admin,28);
        Write("security-inventory.json",inventory);
        Save();
        output.WriteLine($"Corrective security validation passed: {Passed.Count} recorded scenarios; all reversible changes restored.");
    }

    private static async Task Probe(SqlConnection admin,string label,string arrange,string restore,Func<Task> rejected)
    {
        await admin.ExecuteAsync(arrange);
        try { await Assert.ThrowsAsync<InvalidOperationException>(rejected); Passed.Add(label); }
        finally { await admin.ExecuteAsync(restore); }
    }
    private static void Save()=>Write("corrective-scenarios.json",Passed);
    private static void Write(string name,object value)
    {
        var directory=Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")!;
        File.WriteAllText(Path.Combine(directory,name),JsonSerializer.Serialize(value,new JsonSerializerOptions { WriteIndented=true }));
    }
    private sealed class InjectedRollback : Exception;
}
