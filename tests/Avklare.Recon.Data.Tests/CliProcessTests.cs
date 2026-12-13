using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Formats;
using Dapper;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed class CliCommandTests
{
    [Theory]
    [InlineData("missing-value")]
    [InlineData("invalid-id")]
    [InlineData("self-parent")]
    [InlineData("unbound-parent")]
    [InlineData("duplicate-capture")]
    public async Task CaptureDiagnosticArgumentsFailBeforeDatabaseAccess(string scenario)
    {
        var assessment=Guid.NewGuid().ToString();
        var publication=Guid.NewGuid().ToString();
        var capture=Guid.NewGuid().ToString();
        string[] options=scenario switch
        {
            "missing-value" => ["--reconciliation"],
            "invalid-id" => ["--reconciliation","invalid"],
            "self-parent" => ["--reconciliation",capture,"--parent",assessment],
            "unbound-parent" => ["--parent",Guid.NewGuid().ToString()],
            _ => ["--reconciliation",capture,"--reconciliation",capture]
        };
        var result=await CliProcess.RunAsync(["xrpl-assess-retained",assessment,publication,..options]);
        Assert.Equal(2,result.ExitCode);
        Assert.DoesNotContain("AVKLARE_CAPTURE_SQL_TEST",result.Error);
        Assert.DoesNotContain("assessment=",result.Output);
    }

    [Fact]
    public async Task ReplayRejectsModifiedReviewedClassifierWithItsModelIdentifierIntact()
    {
        var project = new DirectoryInfo(AppContext.BaseDirectory);
        while (project is not null && !File.Exists(Path.Combine(project.FullName, "AvklareRecon.slnx")))
            project = project.Parent;
        Assert.NotNull(project);

        var directory = Directory.CreateTempSubdirectory("avklare-replay-fingerprint-").FullName;
        var codec = Path.Combine(directory, "tools", "xrpl-codec");
        var installed = Path.Combine(codec, "node_modules", "ripple-binary-codec");
        Directory.CreateDirectory(installed);
        var files = new[] { "relevance.cjs", "discovery.cjs", "package-lock.json" };
        var report = Path.Combine(directory, "report.json");
        var package = Path.Combine(installed, "package.json");
        try
        {
            foreach (var file in files)
                File.Copy(Path.Combine(project.FullName, "tools", "xrpl-codec", file), Path.Combine(codec, file));
            // The process must fail before starting Node. Only the installed version marker is needed.
            File.WriteAllText(package, """{"version":"2.11.0"}""");
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                experiment = "xrpl-testnet-independent-ledger-v1", codec = "ripple-binary-codec@2.11.0",
                relevanceModel = Avklare.Recon.Sources.Xrpl.XrplEvidenceReplay.OriginalModel,
                outcome = "Completed", failure = (string?)null, networkId = 1,
                endpoint = "https://s.altnet.rippletest.net:51234/", session = $"testnet-1-session-{Guid.NewGuid():N}",
                account = "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa", first = 22581179, last = 22581179,
                responses = Enumerable.Range(1, 8).Select(i => new
                {
                    name = i == 1 ? "001-server_info.json" : $"{i:D3}-ledger.json",
                    bytes = 1, sha256 = new string('0', 64)
                })
            }));

            var approved = await CliProcess.RunAsync(["xrpl-replay", directory, "reviewed"], workingDirectory: directory);
            Assert.Equal(6, approved.ExitCode);
            Assert.Contains("001-server_info.json", approved.Error);

            File.AppendAllText(Path.Combine(codec, "discovery.cjs"), Environment.NewLine + "// Changed without renaming model.");
            var modified = await CliProcess.RunAsync(["xrpl-replay", directory, "reviewed"], workingDirectory: directory);
            Assert.Equal(6, modified.ExitCode);
            Assert.Contains("reviewed classifier fingerprint", modified.Error);
            Assert.Empty(modified.Output);
        }
        finally
        {
            foreach (var file in files)
                File.Delete(Path.Combine(codec, file));
            File.Delete(package);
            File.Delete(report);
            Directory.Delete(installed);
            Directory.Delete(Path.Combine(codec, "node_modules"));
            Directory.Delete(codec);
            Directory.Delete(Path.Combine(directory, "tools"));
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task HelpAndPreviewRunWithoutDatabaseOrSchema()
    {
        var help = await CliProcess.RunAsync(["--help"]);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("migrate", help.Output);
        Assert.Contains("inspect", help.Output);
        Assert.Contains("reemit", help.Output);
        Assert.Empty(help.Error);

        var preview = await CliProcess.RunAsync(["preview", "baseline"]);
        Assert.Equal(0, preview.ExitCode);
        Assert.Contains("data=synthetic mode=preview durable-evidence=absent", preview.Output);
        Assert.Contains("opening=100 movements=15 calculated-closing=115 observed-closing=115 discrepancy=0", preview.Output);
        Assert.Contains("coverage=Unknown", preview.Output);
        Assert.DoesNotContain("statement-id=", preview.Output);
        Assert.Empty(preview.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Server=ALGIEBA;Database=AvklareRecon;Integrated Security=true")]
    [InlineData("Server=unauthorized;Database=AvklareRecon_Test;Integrated Security=true")]
    [InlineData("Server=ALGIEBA;Database=AvklareRecon_Test;User ID=marker;Password=do-not-print")]
    [InlineData("malformed-config")]
    public async Task MigrationRejectsMissingOrUnauthorizedConfiguration(string? configuration)
    {
        var result = await CliProcess.RunAsync(["migrate"], configuration);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("ALGIEBA.AvklareRecon_Test", result.Error);
        Assert.DoesNotContain("do-not-print", result.Output + result.Error);
        Assert.DoesNotContain("applied-scripts=", result.Output);
    }

    [Fact]
    public async Task InvalidArgumentsFailBeforeReadingConfiguration()
    {
        foreach (var args in new string[][]
        {
            ["workflow", "unrecognized", "output"],
            ["workflow", "baseline"],
            ["workflow", "baseline", ""],
            ["inspect", "statement", "bad-id"],
            ["reemit", Guid.Empty.ToString(), "output"],
            ["migrate", "unauthorized"]
        })
        {
            var result = await CliProcess.RunAsync(args, "not-a-connection-string");
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("Invalid command or arguments", result.Error);
            Assert.Empty(result.Output);
        }
    }
}

public sealed partial class SqlCaptureTests
{
    private static string ConnectionConfiguration => Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)!;
    private static string SchemaConfiguration => Environment.GetEnvironmentVariable("AVKLARE_CAMT053_XSD")
        ?? throw new InvalidOperationException("Set AVKLARE_CAMT053_XSD to the pinned XSD.");

    [SqlFact]
    public async Task CliProcessesIssueInspectAndReemitExactBytesInAnIndependentScope()
    {
        using var directory = new ArtifactDirectory();
        var migration = await CliSqlAsync(["migrate"]);
        AssertSuccess(migration);
        Assert.Contains("target=ALGIEBA.AvklareRecon_Test authentication=WindowsIntegrated", migration.Output);
        Assert.Contains("applied-scripts=0", migration.Output);

        var first = await CliSqlAsync(["workflow", "baseline", directory.Path], withSchema: true);
        AssertSuccess(first);
        Assert.Contains("data=synthetic", first.Output);
        Assert.Contains("asset=USD issuer=native interval=101..103", first.Output);
        Assert.Contains("coverage=Complete coverage-reasons=None", first.Output);
        Assert.Contains("balance=Agree balance-reasons=None", first.Output);
        Assert.Contains("opening=100 movements=15 calculated-closing=115 observed-closing=115 discrepancy=0", first.Output);
        Assert.Contains("requested-classification=Verified eligibility=Eligible", first.Output);
        Assert.Contains("classification=Verified", first.Output);
        Assert.Matches(@"independent-manifest=fixture-[0-9a-f]{32}:manifest", first.Output);
        var statementId = first.Id("statement-id");
        Assert.Equal(statementId, first.Id("statement-operation-id"));
        var statement = await Statements.ReadAsync(statementId, Ct);
        Assert.NotNull(statement.IndependentManifest);
        Assert.Equal(first.Id("capture-run-id"), statement.CaptureRunId);
        Assert.Equal(first.Id("reconciliation-id"), statement.Request.ReconciliationId);
        Assert.Equal(first.Id("reconciliation-operation-id"), statement.Request.ReconciliationId);
        Assert.Equal(Q("20"), statement.Entries[0].Movement.Quantity);
        Assert.Equal(Q("-5"), statement.Entries[1].Movement.Quantity);
        Assert.Equal(100, statement.Balance.Opening!.Sequence);
        Assert.Equal(103, statement.Balance.ObservedClosing!.Sequence);
        var path = first.Field("path");
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        new Camt053Renderer(SchemaConfiguration).Validate(bytes);
        var ns = (XNamespace)Camt053Renderer.Namespace;
        var xml = XDocument.Load(path);
        Assert.Equal(statementId.ToString("N"), xml.Descendants(ns + "Stmt").Single().Element(ns + "Id")!.Value);
        Assert.Equal(new[] { "20", "5" }, xml.Descendants(ns + "Ntry").Select(entry => entry.Element(ns + "Amt")!.Value));
        Assert.Equal(new[] { "CRDT", "DBIT" }, xml.Descendants(ns + "Ntry").Select(entry => entry.Element(ns + "CdtDbtInd")!.Value));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), first.Field("sha256"));

        foreach (var (kind, id, expected) in new[]
        {
            ("reconciliation", first.Id("reconciliation-id"), "coverage=Complete"),
            ("statement", statementId, "classification=Verified"),
            ("artifact", statementId, first.Field("sha256"))
        })
        {
            var inspection = await CliSqlAsync(["inspect", kind, id.ToString()]);
            AssertSuccess(inspection);
            Assert.Contains(expected, inspection.Output);
        }

        File.Delete(path);
        var reemit = await CliSqlAsync(["reemit", statementId.ToString(), directory.Path]);
        AssertSuccess(reemit);
        Assert.Equal(path, reemit.Field("path"));
        Assert.Equal(first.Field("sha256"), reemit.Field("sha256"));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Ct));
        var identical = await CliSqlAsync(["reemit", statementId.ToString(), directory.Path]);
        AssertSuccess(identical);
        Assert.Contains("delivery=AlreadyPresent", identical.Output);
        var conflicting = bytes.ToArray();
        conflicting[^1] ^= 1;
        await File.WriteAllBytesAsync(path, conflicting, Ct);
        var conflict = await CliSqlAsync(["reemit", statementId.ToString(), directory.Path]);
        Assert.Equal(5, conflict.ExitCode);
        Assert.Contains("Artifact conflict", conflict.Error);
        Assert.Contains(statementId.ToString(), conflict.Error);
        Assert.Equal(conflicting, await File.ReadAllBytesAsync(path, Ct));

        var second = await CliSqlAsync(["workflow", "baseline", directory.Path], withSchema: true);
        AssertSuccess(second);
        Assert.NotEqual(statementId, second.Id("statement-id"));
        Assert.NotEqual(first.Id("workflow-id"), second.Id("workflow-id"));
        Assert.NotEqual(statement.Request.Scope, (await Statements.ReadAsync(second.Id("statement-id"), Ct)).Request.Scope);
        Assert.Equal(first.Field("sha256"), (await Artifacts.FindAsync(statementId, Camt053Renderer.Family, Ct))!.Sha256);
    }

    [SqlFact]
    public async Task CliReconciliationFailuresRetainEvidenceButIssueNoStatements()
    {
        using var directory = new ArtifactDirectory();
        foreach (var (scenario, exitCode, coverage, balance, amounts) in new[]
        {
            ("omissions", 3, "Incomplete", "Agree", "opening=100 movements=0 calculated-closing=100 observed-closing=100 discrepancy=0"),
            ("no-manifest", 3, "Unknown", "Agree", "opening=100 movements=15 calculated-closing=115 observed-closing=115 discrepancy=0"),
            ("wrong-opening", 4, "Complete", "Disagree", "opening=99 movements=15 calculated-closing=114 observed-closing=115 discrepancy=+1"),
            ("missing-closing", 4, "Complete", "Unknown", "opening=100 movements=15 calculated-closing=115 observed-closing=unknown discrepancy=unknown")
        })
        {
            var run = await CliSqlAsync(["workflow", scenario, directory.Path]);
            Assert.Equal(exitCode, run.ExitCode);
            Assert.Contains($"coverage={coverage}", run.Output);
            Assert.Contains($"balance={balance}", run.Output);
            Assert.Contains(amounts, run.Output);
            Assert.DoesNotContain("statement-operation-id=", run.Output);
            Assert.DoesNotContain("artifact-profile=", run.Output);
            var reconciliationId = run.Id("reconciliation-id");
            var persisted = await Store.ReadReconciliationAsync(reconciliationId, Ct);
            Assert.Equal(coverage, persisted.Coverage.Status.ToString());
            Assert.Equal(balance, persisted.Balance.Status.ToString());
            Assert.Equal(0, await _lease.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM statement.Snapshot WHERE ReconciliationId = @reconciliationId", new { reconciliationId }));
        }
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [SqlFact]
    public async Task CliRecoversCommittedArtifactAfterDeliveryFails()
    {
        using var directory = new ArtifactDirectory();
        var failed = await CliSqlAsync(["workflow", "baseline", Path.Combine(directory.Path, "missing")], withSchema: true);
        Assert.Equal(6, failed.ExitCode);
        var id = failed.Id("statement-id");
        Assert.Contains($"Artifact is committed for statement {id:D}", failed.Error);
        Assert.DoesNotContain("delivery=", failed.Output);
        Assert.Empty(Directory.GetFiles(directory.Path));

        var emitted = await CliSqlAsync(["reemit", id.ToString(), directory.Path]);
        AssertSuccess(emitted);
        Assert.Equal(failed.Field("sha256"), emitted.Field("sha256"));
        Assert.True(File.Exists(emitted.Field("path")));

        var missingSchema = await CliSqlAsync(["workflow", "baseline", directory.Path]);
        Assert.Equal(2, missingSchema.ExitCode);
        Assert.Contains("AVKLARE_CAMT053_XSD", missingSchema.Error);
        var unrenderedId = missingSchema.Id("statement-id");
        Assert.Equal(0, await ArtifactCountAsync(unrenderedId));
        Assert.Equal(6, (await CliSqlAsync(["reemit", unrenderedId.ToString(), directory.Path])).ExitCode);
        var firstEmit = await CliSqlAsync(["emit", unrenderedId.ToString(), directory.Path], withSchema: true);
        AssertSuccess(firstEmit);
        Assert.True(File.Exists(firstEmit.Field("path")));
        Assert.Equal(1, await ArtifactCountAsync(unrenderedId));
    }

    [SqlFact]
    public async Task CliDemoUsesOnlyExplicitTestAuthorization()
    {
        using var directory = new ArtifactDirectory();
        // Capture a run to ensure the fixture network exists. This command never grants authorization.
        var seed = await CliSqlAsync(["workflow", "no-manifest", directory.Path]);
        Assert.Equal(3, seed.ExitCode);
        var network = await _lease.QuerySingleAsync<int>("SELECT NetworkId FROM capture.Run WHERE RunId = @Id",
            new { Id = seed.Id("capture-run-id") });
        var alreadyAuthorized = await _lease.ExecuteScalarAsync<bool>("""
            SELECT CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM statement.OfflineDemoNetwork WHERE NetworkId = @network)
                THEN 1 ELSE 0 END)
            """, new { network });
        if (!alreadyAuthorized)
        {
            var denied = await CliSqlAsync(["workflow", "demo", directory.Path], withSchema: true);
            Assert.Equal(6, denied.ExitCode);
            Assert.Contains("explicit SQL authorization", denied.Error);
            Assert.DoesNotContain("statement-id=", denied.Output);
            await _lease.ExecuteAsync("INSERT statement.OfflineDemoNetwork(NetworkId) VALUES (@network)", new { network });
        }

        try
        {
            var demo = await CliSqlAsync(["workflow", "demo", directory.Path], withSchema: true);
            AssertSuccess(demo);
            Assert.Contains("coverage=Unknown coverage-reasons=SourceRecordSetUnverified", demo.Output);
            Assert.Contains("classification=Demonstration classification-reason=IndependentRecordSetAbsent", demo.Output);
            Assert.DoesNotContain("classification=Verified", demo.Output);
            Assert.Contains("<AddtlStmtInf>Demonstration</AddtlStmtInf>", await File.ReadAllTextAsync(demo.Field("path"), Ct));
        }
        finally
        {
            if (!alreadyAuthorized)
                await _lease.ExecuteAsync("DELETE statement.OfflineDemoNetwork WHERE NetworkId = @network", new { network });
        }
    }

    private static Task<CliResult> CliSqlAsync(string[] args, bool withSchema = false) =>
        CliProcess.RunAsync(args, ConnectionConfiguration, withSchema ? SchemaConfiguration : null);

    private static void AssertSuccess(CliResult result)
    {
        Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}\n{result.Output}\n{result.Error}");
        Assert.Empty(result.Error);
    }
}

internal sealed record CliResult(int ExitCode, string Output, string Error)
{
    internal Guid Id(string field) => Guid.Parse(Field(field));

    internal string Field(string name)
    {
        var match = Regex.Match(Output, $@"(?:^|\s){Regex.Escape(name)}=(?<value>[^\r\n]+)", RegexOptions.Multiline);
        Assert.True(match.Success, $"Missing {name} in output:\n{Output}\n{Error}");
        return name == "path" ? match.Groups["value"].Value : match.Groups["value"].Value.Split(' ')[0];
    }
}

internal static class CliProcess
{
    internal static async Task<CliResult> RunAsync(string[] arguments, string? configuration = null, string? schema = null,
        string? workingDirectory = null)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "Avklare.Recon.Cli.dll");
        Assert.True(File.Exists(executable), "CLI executable missing from the test output.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(executable);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Remove(CaptureDatabase.TestConfiguration);
        start.Environment.Remove("AVKLARE_CAMT053_XSD");
        if (configuration is not null)
            start.Environment[CaptureDatabase.TestConfiguration] = configuration;
        if (schema is not null)
            start.Environment["AVKLARE_CAMT053_XSD"] = schema;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the CLI process.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw new TimeoutException("The CLI process did not exit in 60 seconds.");
        }
        return new(process.ExitCode, await output, await error);
    }
}
