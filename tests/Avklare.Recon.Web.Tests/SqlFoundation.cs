using Avklare.Recon.Data;
using Avklare.Recon.Migrations;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

[assembly:CollectionBehavior(DisableTestParallelization=true)]
namespace Avklare.Recon.Web.Tests;

public static class SqlFoundation
{
    public const string Principal="Mission015IdentityRuntime";
    public static readonly MigrationManifest Manifest=new();
    public static string WebDatabase => Environment.GetEnvironmentVariable("AVKLARE_WEB_VALIDATION_TARGET") switch
    {
        null or "AvklareRecon_IdentityTest" => "AvklareRecon_IdentityTest",
        "AvklareRecon_DeploymentTest" => "AvklareRecon_DeploymentTest",
        _ => throw new InvalidOperationException("Unexpected Web validation database.")
    };
    public static string ManagedFundingDatabase => Environment.GetEnvironmentVariable("AVKLARE_MANAGED_FUNDING_VALIDATION_TARGET") switch
    {
        null => WebDatabase,
        "AvklareRecon_IdentityTest" => "AvklareRecon_IdentityTest",
        "AvklareRecon_DeploymentTest" => "AvklareRecon_DeploymentTest",
        _ => throw new InvalidOperationException("Unexpected managed funding validation database.")
    };

    public static string TestConnection(string database) => Environment.GetEnvironmentVariable(database switch
    {
        "AvklareRecon_IdentityTest" => "AVKLARE_IDENTITY_SQL_TEST",
        "AvklareRecon_DeploymentTest" => "AVKLARE_DEPLOYMENT_SQL_TEST",
        _ => throw new InvalidOperationException("Unexpected curated validation database.")
    }) ?? throw new InvalidOperationException("Explicit guarded SQL validation configuration required.");

    public static string Connection(string database) => $"Server=ALGIEBA;Database={database};Integrated Security=true;Encrypt=true;TrustServerCertificate=true";
    internal static int ReleaseVersion(string database) =>
        database == "AvklareRecon_IdentityTest" ? WebRuntimeSecurity.Release : 28;

    public static DeploymentDatabase Migration(string database,int? version=null,DeploymentOperation operation=DeploymentOperation.Upgrade)
    {
        var connection=new SqlConnectionStringBuilder(TestConnection(database)){Pooling=false}.ConnectionString;
        var targetVersion = version ?? ReleaseVersion(database);
        return new(connection,new("ALGIEBA","ALGIEBA",database,"dbo",DeploymentAuthorization.CuratedStream,operation,DeploymentMode.LocalValidation,Manifest.ReleaseHash(targetVersion),targetVersion));
    }
    public static IdentityDatabase Runtime(string? database=null,string principal=Principal,string? releaseHash=null)
    {
        database ??= WebDatabase;
        return new(TestConnection(database), new("ALGIEBA","ALGIEBA",database,principal,releaseHash??Manifest.ReleaseHash(ReleaseVersion(database)),true),
            async(c,t)=>await c.ExecuteAsync(new CommandDefinition("EXECUTE AS USER='"+principal.Replace("'","''",StringComparison.Ordinal)+"'",cancellationToken:t)));
    }
    public static async Task InitializeAsync()
    {
        var test=new CaptureDatabase(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration) ?? throw new InvalidOperationException("TEST target is required."));
        await using(var verified=await test.OpenAsync())
        {
            Assert.Equal("dbo",await verified.ExecuteScalarAsync<string>("SELECT USER_NAME()"));
            var before=(await SchemaCatalog.ReadAsync(verified)).Hash;
            var result=test.Migrate(); Assert.True(result.Successful,result.Error is SqlException error ? $"{error.Message} (procedure {error.Procedure}, line {error.LineNumber})" : result.Error?.Message);
            Assert.Equal(before,(await SchemaCatalog.ReadAsync(verified)).Hash);
            await IdentitySecurity.ValidateSchemaAsync(verified, version: WebRuntimeSecurity.Release);
        }
        await using(var fresh=await Migration("AvklareRecon_IdentityTest").OpenMigrationAsync())
        {
            var hasRelease=await fresh.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE object_id=OBJECT_ID('dbo.AvklareDeploymentRelease')");
            if(hasRelease==0)
            {
                Assert.Equal(0,await fresh.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped=0"));
                var initial=Migration("AvklareRecon_IdentityTest",17,DeploymentOperation.Initialize);
                await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(initial).RunAsync(Manifest,
                    i=>i==18 ? throw new InjectedFailure() : Task.CompletedTask));
                Assert.Equal(0,await fresh.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped=0"));
                var v16=await new MigrationRunner(Migration("AvklareRecon_IdentityTest",16,DeploymentOperation.Initialize)).RunAsync();
                Assert.Equal(18,v16.Executed.Count);
                await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration("AvklareRecon_IdentityTest")).RunAsync(Manifest,
                    i=>i==18 ? throw new InjectedFailure() : Task.CompletedTask));
                Assert.Null(await fresh.ExecuteScalarAsync<int?>("SELECT SCHEMA_ID('identity')"));
                Assert.Equal(18,await fresh.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AvklareDeploymentJournal"));
            }
        }
        foreach(var name in new[]{"AvklareRecon_IdentityTest","AvklareRecon_DeploymentTest"})
        {
            await using(var baseline=await Migration(name).OpenMigrationAsync())
            {
                if (await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==27)
                {
                    const string journal = "SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal";
                    var before = (await baseline.QueryAsync<string>(journal)).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==31 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(27,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Equal(before,(await baseline.QueryAsync<string>(journal)).ToArray());
                    Assert.Null(await baseline.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('managed.ClaimScoped')"));
                    await ManagedWalletSecurity.ValidateSchemaAsync(baseline, version:27);
                }
                if (await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==26)
                {
                    const string journal = "SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal";
                    var before = (await baseline.QueryAsync<string>(journal)).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==30 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(26,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Equal(before,(await baseline.QueryAsync<string>(journal)).ToArray());
                    Assert.Null(await baseline.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('managed.NetworkEvidence')"));
                    await ManagedWalletSecurity.ValidateSchemaAsync(baseline, version:26);
                }
                if (await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==25)
                {
                    const string journal = "SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal";
                    var before = (await baseline.QueryAsync<string>(journal)).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==29 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(25,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Equal(before,(await baseline.QueryAsync<string>(journal)).ToArray());
                    await ManagedWalletSecurity.ValidateSchemaAsync(baseline, version:25);
                }
                if (await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==24)
                {
                    var before = await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal");
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==28 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(24,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Null(await baseline.ExecuteScalarAsync<int?>("SELECT SCHEMA_ID('managed')"));
                    Assert.Equal(before,(await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray());
                }
                if(await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==21)
                {
                    var receipts=(await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==25 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(21,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Null(await baseline.ExecuteScalarAsync<int?>("SELECT SCHEMA_ID('opening')"));
                    Assert.Equal(receipts,(await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray());
                }
                if(await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==20)
                {
                    var receipts=(await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==24 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(20,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Equal(receipts,(await baseline.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2),'|',CONVERT(varchar(33),AppliedAtUtc,126)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray());
                    await PortfolioSecurity.ValidateSchemaAsync(baseline,version:20);
                }
                if(await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==19)
                {
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==23 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(19,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    await PortfolioSecurity.ValidateSchemaAsync(baseline,version:19);
                }
                if(await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==18)
                {
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==21 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Null(await baseline.ExecuteScalarAsync<int?>("SELECT SCHEMA_ID('portfolio')"));
                    Assert.Equal(18,await baseline.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                }
            }
            await using(var before=await Migration(name).OpenMigrationAsync())
            {
                if(await before.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease")==17)
                {
                    var receipts=(await before.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray();
                    await Assert.ThrowsAsync<InjectedFailure>(()=>new MigrationRunner(Migration(name)).RunAsync(Manifest,
                        i=>i==20 ? throw new InjectedFailure() : Task.CompletedTask));
                    Assert.Equal(17,await before.ExecuteScalarAsync<int>("SELECT Version FROM dbo.AvklareDeploymentRelease"));
                    Assert.Equal(receipts,(await before.QueryAsync<string>("SELECT CONCAT(Ordinal,'|',ScriptName,'|',CONVERT(varchar(64),Sha256,2)) FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal")).ToArray());
                    await IdentitySecurity.ValidateSchemaAsync(before,version:17);
                }
            }
            var results=await Task.WhenAll(new MigrationRunner(Migration(name)).RunAsync(),new MigrationRunner(Migration(name)).RunAsync());
            Assert.True(results.Sum(r=>r.Executed.Count) is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8);
            Assert.Empty((await new MigrationRunner(Migration(name)).RunAsync()).Executed);
            await using var admin=await Migration(name).OpenMigrationAsync();
            await IdentitySecurity.ValidateSchemaAsync(admin, version: ReleaseVersion(name));
            await ManagedWalletSecurity.ValidateSchemaAsync(admin, version: ReleaseVersion(name));
            await admin.ExecuteAsync("IF USER_ID('Mission018ManagedRuntime') IS NULL BEGIN CREATE USER Mission018ManagedRuntime WITHOUT LOGIN; ALTER ROLE AvklareManagedRuntime ADD MEMBER Mission018ManagedRuntime; END;");
            await admin.ExecuteAsync("IF USER_ID('Mission015IdentityRuntime') IS NULL BEGIN CREATE USER Mission015IdentityRuntime WITHOUT LOGIN; ALTER ROLE AvklareIdentityRuntime ADD MEMBER Mission015IdentityRuntime; END;");
            await admin.ExecuteAsync("IF USER_ID('Mission016PortfolioRuntime') IS NULL BEGIN CREATE USER Mission016PortfolioRuntime WITHOUT LOGIN; ALTER ROLE AvklarePortfolioRuntime ADD MEMBER Mission016PortfolioRuntime; END;");
            await admin.ExecuteAsync("IF USER_ID('Mission017OpeningRuntime') IS NULL BEGIN CREATE USER Mission017OpeningRuntime WITHOUT LOGIN; ALTER ROLE AvklareOpeningRuntime ADD MEMBER Mission017OpeningRuntime; END; IF USER_ID('Mission017OpeningWorker') IS NULL BEGIN CREATE USER Mission017OpeningWorker WITHOUT LOGIN; ALTER ROLE AvklareOpeningWorker ADD MEMBER Mission017OpeningWorker; END;");
            await using var runtime=Runtime(name).CreateConnection(); await runtime.OpenAsync(); await Runtime(name).VerifyAsync(runtime);
            foreach(var sql in new[]{"SELECT * FROM capture.Network","SELECT * FROM statement.Snapshot","SELECT * FROM verification.Publication","SELECT * FROM dbo.AvklareDeploymentJournal",
                "UPDATE [identity].AspNetRoles SET Name=Name","DELETE FROM [identity].SecurityEvent","DELETE FROM [identity].AspNetUsers","DELETE FROM [identity].AspNetUserTokens","UPDATE [identity].AspNetUserRoles SET RoleId=RoleId","SELECT * FROM [identity].AspNetUserLogins","SELECT * FROM [identity].SecurityEvent","CREATE TABLE [identity].Forbidden(Id int)","ALTER ROLE db_owner ADD MEMBER Mission015IdentityRuntime"})
                await Assert.ThrowsAsync<SqlException>(()=>runtime.ExecuteAsync(sql));
        }
    }
    private sealed class InjectedFailure:Exception;
}

public sealed class MigrationTests
{
    [Fact]
    public async Task FreshRollbackUpgradeBothPathsAndRestrictedPrincipals() => await SqlFoundation.InitializeAsync();
}
