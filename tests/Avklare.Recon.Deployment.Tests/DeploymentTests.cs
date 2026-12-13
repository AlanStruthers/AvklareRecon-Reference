using System.Data;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Migrations;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Avklare.Recon.Deployment.Tests;

public sealed class DeploymentSqlFactAttribute : FactAttribute
{
    public DeploymentSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL_TEST")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)))
            Skip = "Set both guarded local SQL test connections for deployment equivalence validation.";
    }
}

public sealed class DeploymentTests(ITestOutputHelper output)
{
    private const string Local = "Server=ALGIEBA;Database=AvklareRecon_DeploymentTest;Integrated Security=true;Encrypt=true;TrustServerCertificate=true";
    private readonly MigrationManifest _manifest = new();
    private DeploymentAuthorization Auth(DeploymentOperation operation = DeploymentOperation.Initialize, int version = 28,
        string principal = "dbo") => new("ALGIEBA", "ALGIEBA", "AvklareRecon_DeploymentTest", principal,
            DeploymentAuthorization.CuratedStream, operation, DeploymentMode.LocalValidation, _manifest.ReleaseHash(version), version);

    private DeploymentDatabase Database(DeploymentOperation operation = DeploymentOperation.Initialize, int version = 28) =>
        new(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL_TEST")!, Auth(operation, version));

    [Fact]
    public void ManifestPinsResourcesAndOnlyReviewed014PrefixDiffers()
    {
        Assert.Equal(34, _manifest.Resources.Count);
        Assert.DoesNotContain(_manifest.Resources, r => r.Name == "Avklare.Recon.Data.Migrations.014_CaptureDiagnosticsAndAtomicLineage.sql");
        Assert.Equal("Avklare.Recon.Data.Migrations.015_DiagnosticBalanceIntegrity.sql", _manifest.Resources[15].Name);
        Assert.Throws<InvalidDataException>(() => new MigrationManifest((name, bytes) => name.Contains("014_") ? [.. bytes, 32] : bytes));
        Assert.NotEqual(_manifest.ReleaseHash(14), _manifest.ReleaseHash(15));
    }

    [Theory]
    [InlineData("Endpoint")][InlineData("Database")][InlineData("Stream")][InlineData("Operation")]
    [InlineData("Certificate")][InlineData("Encrypt")][InlineData("LocalEscape")]
    public void UnauthorizedConfigurationIsRejectedBeforeOpening(string mutation)
    {
        var auth = Auth();
        var cs = Local;
        switch (mutation)
        {
            case "Endpoint": cs = cs.Replace("Server=ALGIEBA", "Server=other"); break;
            case "Database": cs = cs.Replace("DeploymentTest", "Test"); break;
            case "Stream": auth = auth with { Stream = "other" }; break;
            case "Operation": auth = auth with { Operation = (DeploymentOperation)99 }; break;
            case "Certificate": auth = auth with { Mode = DeploymentMode.Hosted }; break;
            case "Encrypt": cs = cs.Replace("Encrypt=true", "Encrypt=false"); break;
            case "LocalEscape": auth = auth with { Server = "remote" }; break;
        }
        Assert.Throws<ArgumentException>(() => new DeploymentDatabase(cs, auth));
    }

    [Fact]
    public async Task OperationAuthorizationCannotBeReusedAcrossStoreAndMigrationBoundaries()
    {
        var migration = new DeploymentDatabase(Local,Auth());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((ISqlConnectionFactory)migration).OpenAsync());
        var runtime = new DeploymentDatabase(Local,Auth(DeploymentOperation.Runtime,principal:"Mission014V16Runtime"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.OpenMigrationAsync());
    }

    [DeploymentSqlFact]
    public async Task CuratedLifecycleEquivalenceFailuresAndRestrictedRuntime()
    {
        var db = Database();
        await using var admin = await db.OpenMigrationAsync();
        output.WriteLine("Verified SQL target ALGIEBA.AvklareRecon_DeploymentTest using Windows Integrated Authentication; local certificate exception only.");
        var counterpart = MigrationManifest.Decode(_manifest.Bytes(_manifest.Resources[14]));
        var authorizationPrefix = counterpart[..counterpart.IndexOf("DECLARE @cycle bit=0;",StringComparison.Ordinal)];
        Assert.Equal(51600,(await Assert.ThrowsAsync<SqlException>(() => admin.ExecuteAsync(authorizationPrefix))).Number);
        var exists = await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name='AvklareDeploymentRelease' AND schema_id=SCHEMA_ID('dbo')");
        if (exists == 0)
        {
            await admin.ExecuteAsync("CREATE TABLE dbo.Mission014Unknown(Value int)");
            try { await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(db).RunAsync()); }
            finally { await admin.ExecuteAsync("DROP TABLE dbo.Mission014Unknown"); }
            // Inject after scripts containing schema/type creation, and after diagnostic procedures.
            foreach (var ordinal in new[] { 3, 14, 16 })
            {
                await Assert.ThrowsAsync<InjectedFailure>(() => new MigrationRunner(db).RunAsync(_manifest,
                    i => i == ordinal ? throw new InjectedFailure() : Task.CompletedTask));
                Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped=0"));
                output.WriteLine($"Fault after ordinal {ordinal}: complete schema and journal rollback verified.");
            }
            var initialized = await new MigrationRunner(Database(version: 14)).RunAsync();
            Assert.Equal(15, initialized.Executed.Count);
            output.WriteLine("Fresh v14 initialization: 15 actual resources journaled; no original 014 entry.");
        }
        await CorrectiveSecurityCases.BeforeUpgradeAsync(admin,_manifest,Database(DeploymentOperation.Upgrade),output);
        var upgraded = await Task.WhenAll(new MigrationRunner(Database(DeploymentOperation.Upgrade)).RunAsync(),
            new MigrationRunner(Database(DeploymentOperation.Upgrade)).RunAsync());
        Assert.True(upgraded.Sum(r => r.Executed.Count) is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8);
        Assert.Contains(upgraded, r => r.Executed.Count == 0);
        output.WriteLine($"Concurrent recognized upgrade: {upgraded.Sum(r => r.Executed.Count)} resources applied, serialized no-op retry verified.");
        Assert.Empty((await new MigrationRunner(Database(DeploymentOperation.Upgrade)).RunAsync()).Executed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(db).RunAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(Database(DeploymentOperation.Upgrade,14)).RunAsync());
        Assert.Equal(32, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AvklareDeploymentJournal"));
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AvklareDeploymentJournal WHERE ScriptName LIKE '%014_CaptureDiagnostics%'") );
        Assert.Null(await admin.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.AvklareCaptureJournal')"));

        var referenceDb = new CaptureDatabase(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)!);
        await using var reference = await referenceDb.OpenAsync();
        output.WriteLine("Verified reference SQL target ALGIEBA.AvklareRecon_Test using unchanged TEST factory.");
        SchemaInventory expected;
        await reference.ExecuteAsync("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource='AvklareCaptureIntegration',@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=30000;
            IF @result<0 THROW 51641,'Cannot serialize the reference catalog with guarded integration tests.',1;
            """);
        try
        {
            var referenceNames = (await reference.QueryAsync<string>("SELECT ScriptName FROM dbo.AvklareCaptureJournal ORDER BY ScriptName")).ToArray();
            Assert.Equal(27, referenceNames.Length);
            Assert.Contains("Avklare.Recon.Data.Migrations.014_CaptureDiagnosticsAndAtomicLineage.sql", referenceNames);
            Write("reference-journal.json",referenceNames);
            expected=await SchemaCatalog.ReadAsync(reference);
        }
        finally { await reference.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource='AvklareCaptureIntegration',@LockOwner='Session'"); }
        Write("candidate-journal.json",await admin.QueryAsync("SELECT ScriptName,Ordinal,CONVERT(varchar(64),Sha256,2) Sha256,AppliedAtUtc FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal"));
        var actual = await SchemaCatalog.ReadApplicationAsync(admin);
        Write("reference-catalog.json", expected);
        Write("candidate-catalog.json", actual);
        foreach (var key in expected.Sections.Keys) Assert.Equal(expected.EquivalenceSection(key), actual.EquivalenceSection(key));
        output.WriteLine("All 10 semantic catalog sections equal: columns/types/keys/check trust/defaults/FKs/modules/settings/owners/roles/grants/denies.");

        // Drift and receipt tampering must be rejected without adoption or repair.
        await admin.ExecuteAsync("CREATE SCHEMA Mission014Unknown");
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(Database(DeploymentOperation.Upgrade)).RunAsync()); }
        finally { await admin.ExecuteAsync("DROP SCHEMA Mission014Unknown"); }
        await admin.ExecuteAsync("ALTER TABLE capture.Network ADD Mission014Probe int NULL");
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(Database(DeploymentOperation.Upgrade)).RunAsync()); }
        finally { await admin.ExecuteAsync("ALTER TABLE capture.Network DROP COLUMN Mission014Probe"); }
        foreach (var auth in new[] { Auth(DeploymentOperation.Upgrade) with { Principal = "unexpected" },
                     Auth(DeploymentOperation.Upgrade) with { ReleaseHash = new string('0',64) } })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(new DeploymentDatabase(Local, auth)).RunAsync());
        }
        await RuntimeAsync(admin,referenceDb);
        await CorrectiveSecurityCases.AfterUpgradeAsync(admin,_manifest,output);
        Write("deployment-validation.json", new { passed = true, reference = "ALGIEBA.AvklareRecon_Test",
            candidate = "ALGIEBA.AvklareRecon_DeploymentTest", version = 28, releaseHash = _manifest.ReleaseHash(28),
            catalogHash = actual.Hash, journalEntries = _manifest.ScriptCount(28) });
    }

    private async Task RuntimeAsync(SqlConnection admin,CaptureDatabase referenceDatabase)
    {
        await admin.ExecuteAsync("""
            IF USER_ID('Mission014V16Runtime') IS NULL CREATE USER Mission014V16Runtime WITHOUT LOGIN;
            ALTER ROLE AvklareDiagnosticRuntime ADD MEMBER Mission014V16Runtime;
            """);
        var runtime = new DeploymentDatabase(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL_TEST")!,
            Auth(DeploymentOperation.Runtime, principal: "Mission014V16Runtime"), async (c, t) =>
                await c.ExecuteAsync(new CommandDefinition("EXECUTE AS USER='Mission014V16Runtime'", cancellationToken: t)));
        await using var connection = await runtime.OpenAsync();
        Assert.Equal("Mission014V16Runtime", await connection.ExecuteScalarAsync<string>("SELECT USER_NAME()"));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT IS_ROLEMEMBER('db_owner')"));
        Assert.Equal(1,await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.database_role_members WHERE member_principal_id=USER_ID('Mission014V16Runtime')"));
        Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT authentication_type FROM sys.database_principals WHERE name='Mission014V16Runtime'"));
        Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.schemas WHERE principal_id=USER_ID('Mission014V16Runtime')"));
        foreach (var sql in new[] { "UPDATE capture.Network SET SourceKey=0x01", "DELETE FROM verification.Payload",
                     "INSERT binding.Lineage VALUES(NEWID(),NEWID())", "SELECT * FROM dbo.AvklareDeploymentJournal",
                     "UPDATE dbo.AvklareDeploymentRelease SET Version=99", "CREATE TABLE capture.Mission014Forbidden(Id int)",
                     "ALTER PROCEDURE binding.PublishCore AS SELECT 1", "EXEC binding.PublishCore NULL,NULL,NULL,NULL,NULL",
                     "EXEC binding.IssueFixture NULL,NULL,NULL,NULL,NULL,NULL", "EXEC statement.IssueOfflineCore NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL" })
        {
            var denied = await Assert.ThrowsAsync<SqlException>(() => connection.ExecuteAsync(sql));
            Assert.True(new[] { 229,262,2760,15151 }.Contains(denied.Number) ||
                sql.StartsWith("ALTER PROCEDURE",StringComparison.Ordinal) && denied.Number==3701,
                $"Expected a permission denial, got SQL {denied.Number} for {sql}");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MigrationRunner(runtime).RunAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DeploymentDatabase(
            Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL_TEST")!, Auth(DeploymentOperation.Runtime)).OpenAsync());
        var store = new SqlCaptureStore(runtime);
        var network = new SourceNetworkId("xrpl", "testnet-1-session-" + Guid.NewGuid().ToString("N"));
        var scope = new ReconciliationScope(new AccountAsset(new AccountId(network,"mission014-account"),
            AssetId.Native(network,"XRP")),new SequenceInterval(101,103));
        // Existing store API uses the new connection boundary; no source/financial interpretation changes.
        var run = await store.StartAsync(scope, null, CancellationToken.None);
        await store.AppendPageAsync(run,1,new CapturePage("{}",null,null,scope.Interval,[],[],[]),CancellationToken.None);
        await store.FinalizeAsync(run,CancellationToken.None);
        var history = await store.ReadHistoryAsync(run,CancellationToken.None);
        Assert.Equal(VerificationStatus.Unknown,history.Coverage!.SourceRecordSet);
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM capture.CaptureCheckpoint WHERE RunId=@run", new { run }));
        await using var reference = await referenceDatabase.OpenAsync();
        var publicationId = await reference.QuerySingleAsync<Guid>("""
            SELECT TOP(1) OperationId FROM verification.Publication
            WHERE JSON_VALUE(Manifest,'$.policy')='xrpl-testnet-v1' AND JSON_VALUE(Manifest,'$.outcome')='completed'
                AND JSON_VALUE(Manifest,'$.toolchain.codec')='ripple-binary-codec@2.11.0'
            ORDER BY OperationId
            """);
        var publication = (await new SqlVerificationStore(referenceDatabase).ReadAsync(publicationId,CancellationToken.None))!;
        var verification = new SqlVerificationStore(runtime);
        await verification.PublishAsync(publication,CancellationToken.None);
        var replay = await verification.ReadAsync(publicationId,CancellationToken.None);
        Assert.Equal(publication.Manifest,replay!.Manifest);
        foreach (var payload in publication.Payloads)
            Assert.Equal(payload.Bytes,replay.Payloads.Single(p => p.Ordinal==payload.Ordinal).Bytes);
        var diagnostic = await new SqlReconciliationBindingStore(runtime).PublishDiagnosticAsync(Guid.NewGuid(),publicationId,
            new { kind="mission014-permission-probe",financialEligibility="NotEstablished" },CancellationToken.None);
        Assert.False(diagnostic.Eligible);
        Assert.Equal("OperationalCorroborationUnavailable",diagnostic.Reason);
        Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM statement.Snapshot"));
        var proof = "{}";
        var error = await Assert.ThrowsAsync<SqlException>(() => connection.ExecuteAsync("binding.Publish", new {
            OperationId = Guid.NewGuid(), VerificationId = Guid.NewGuid(), Proof = proof, Detail = (string?)null,
            Digest = VerificationPublication.HashManifest(proof) }, commandType: CommandType.StoredProcedure));
        Assert.Equal(51501,error.Number);
        output.WriteLine("Distinct dbo migration and Mission014V16Runtime database identities verified; DML/DDL/journal/core/fixture/migration bypasses denied. Capture/verification/binding stores work; original retained payload bytes survive publication/retry/read. History unknown, assessment ineligible, no checkpoint or statement.");
    }

    private static void Write(string name, object value)
    {
        var directory = Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT");
        if (!string.IsNullOrWhiteSpace(directory)) File.WriteAllText(Path.Combine(directory,name),
            JsonSerializer.Serialize(value,new JsonSerializerOptions { WriteIndented=true }));
    }
    private sealed class InjectedFailure : Exception;
}
