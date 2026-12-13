using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Formats;
using Avklare.Recon.Sources.Xrpl;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Cli;

internal static class Commands
{
    private const int Usage = 2;
    private const int Coverage = 3;
    private const int Balance = 4;
    private const int Conflict = 5;
    private const int Failure = 6;
    private const string SchemaVariable = "AVKLARE_CAMT053_XSD";

    private const string Help = """
        Avklare Recon | offline fixtures and XRPL Testnet
        Commands
          help
          migrate
          preview <scenario>
          workflow <scenario> <output-directory>
          inspect <reconciliation|statement|artifact> <id>
          emit <statement-id> <output-directory>
          reemit <statement-id> <output-directory>
          xrpl-head <endpoint>
          xrpl-ledger <endpoint> <ledger>
          xrpl-experiment <endpoint> <account> <first> <last> <output-directory>
          xrpl-replay <evidence-directory> <original|reviewed> [monitored-account ...]
          xrpl-publish-evidence <operation-guid> <directory> [second-directory] [--parent <guid>]
          xrpl-replay-publication <operation-guid>
          xrpl-assess-retained <assessment-guid> <verification-guid> [--reconciliation <guid> ...] [--parent <guid>]
          xrpl-reconcile <endpoint> <account> <first> <last> XRP
          xrpl-reconcile <endpoint> <account> <first> <last> <currency> <issuer>

        Testnet endpoints: ripple, labs, honeycluster. Use pinned inclusive intervals of 1 to 32 ledgers.
        xrpl-experiment checks transaction trees and account history with local evidence and no SQL.
        Live reconciliation persists evidence in ALGIEBA.AvklareRecon_Test and reports coverage and balance separately.
        Scenarios: baseline, omissions, no-manifest, wrong-opening, missing-closing, demo
        migrate targets only ALGIEBA.AvklareRecon_Test.
        preview performs fixture calculations without SQL or XSD.
        demo requires explicit authorization of the offline fixture network.
        emit can create a missing artifact. reemit delivers only committed bytes.
        Configuration: AVKLARE_CAPTURE_SQL_TEST and AVKLARE_CAMT053_XSD.
        """;

    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            return args switch
            {
                [] or ["help" or "--help" or "-h"] => ShowHelp(),
                ["migrate"] => Migrate(cancellationToken),
                ["xrpl-head", var endpoint] => await XrplAsync(endpoint, null, null, cancellationToken),
                ["xrpl-ledger", var endpoint, var index] when TryLedger(index, out var ledger) =>
                    await XrplAsync(endpoint, ledger, null, cancellationToken),
                ["xrpl-experiment", var endpoint, var account, var first, var last, var evidence]
                    when TryLedger(first, out var from) && TryLedger(last, out var to) =>
                    await RunExperimentAsync(endpoint, account, from, to, evidence, cancellationToken),
                ["xrpl-replay", var directory, "original"] =>
                    await LedgerReplayCommand.RunAsync(directory, reviewed: false, [], cancellationToken),
                ["xrpl-replay", var directory, "reviewed", .. var monitored] when monitored.Length <= 15 =>
                    await LedgerReplayCommand.RunAsync(directory, reviewed: true, monitored, cancellationToken),
                ["xrpl-publish-evidence", var operation, .. var evidence] when Guid.TryParse(operation, out var operationId) =>
                    await PublishEvidenceAsync(operationId, evidence, cancellationToken),
                ["xrpl-replay-publication", var operation] when Guid.TryParse(operation, out var operationId) =>
                    await VerificationEvidenceCommand.ReplayAsync(new SqlVerificationStore(Database()), operationId, cancellationToken),
                ["xrpl-assess-retained", var operation, var publication, .. var bindingArgs]
                    when Guid.TryParse(operation, out var assessmentId) && assessmentId != Guid.Empty &&
                         Guid.TryParse(publication, out var publicationId) && publicationId != Guid.Empty =>
                    await AssessRetainedAsync(assessmentId, publicationId, bindingArgs, cancellationToken),
                ["xrpl-reconcile", var endpoint, var account, var first, var last, var currency, .. var rest]
                    when TryLedger(first, out var from) && TryLedger(last, out var to) &&
                         (rest.Length == 1 || rest.Length == 0 && currency == "XRP") =>
                    await XrplAsync(endpoint, null, new(account, from, to, currency, rest.SingleOrDefault()), cancellationToken),
                ["preview", var name] when TryScenario(name, out var scenario) => await PreviewAsync(scenario, cancellationToken),
                ["workflow", var name, var output] when !string.IsNullOrWhiteSpace(output) && TryScenario(name, out var scenario) =>
                    await WorkflowAsync(scenario, output, cancellationToken),
                ["inspect", ("reconciliation" or "statement" or "artifact") and var kind, var value] when TryId(value, out var id) =>
                    await InspectAsync(kind, id, cancellationToken),
                [("emit" or "reemit") and var command, var value, var output]
                    when !string.IsNullOrWhiteSpace(output) && TryId(value, out var id) =>
                    await EmitAsync(new SqlStatementArtifactStore(Database()), id, output, command == "reemit", cancellationToken),
                _ => Error(Usage, "Invalid command or arguments. Run help for syntax.")
            };
        }
        catch (ConfigurationException ex)
        {
            return Error(Usage, ex.Message);
        }
        catch (CaptureRunException) when (cancellationToken.IsCancellationRequested)
        {
            return Error(130, "Cancelled. A capture run may have retained partial evidence.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Error(130, "Cancelled. Previously committed operations remain available.");
        }
        catch (ArtifactConflictException)
        {
            return Error(Conflict, "Artifact conflict. The existing file was preserved. Choose a different directory to deliver stored bytes.");
        }
        catch (SqlException ex) when (ex.Number == 51302)
        {
            return Error(Conflict, "Artifact conflict. A different artifact is already committed. Use reemit to retrieve it.");
        }
        catch (SqlException ex) when (ex.Number == 51205)
        {
            return Error(Failure, "Demonstration requires explicit SQL authorization for the offline fixture network.");
        }
        catch (SqlException ex)
        {
            return Error(Failure, $"SQL operation failed (SQL error {ex.Number}). Check the test configuration and explicit migration status.");
        }
        catch (CaptureRunException ex) when (args is ["xrpl-reconcile", ..])
        {
            var cause = ex.InnerException is AggregateException aggregate ? aggregate.InnerExceptions[0] : ex.InnerException;
            var detail = cause is SqlException sql ? $"SQL error {sql.Number}" : cause?.Message;
            return Error(Failure, $"{ex.Message} {detail}");
        }
        catch (Exception ex) when (args is ["xrpl-head" or "xrpl-ledger" or "xrpl-reconcile", ..] &&
            ex is FormatException or InvalidDataException or JsonException or HttpRequestException or TimeoutException or XrplRpcException)
        {
            return Error(Failure, ex.Message);
        }
        catch (Exception ex)
        {
            return Error(Failure, $"Operation failed ({ex.GetType().Name}). Check the command inputs and configured test dependencies.");
        }
    }

    private sealed record XrplRequest(string Account, uint First, uint Last, string Currency, string? Issuer);

    private static Task<int> AssessRetainedAsync(Guid assessment, Guid publication, string[] args, CancellationToken token)
    {
        var reconciliations = new List<Guid>();
        Guid? parent = null;
        for (var index = 0; index < args.Length; index += 2)
        {
            if (index+1 == args.Length || !Guid.TryParse(args[index+1],out var id) || id == Guid.Empty)
                throw new ConfigurationException("Use valid reconciliation and parent IDs.");
            if (args[index] == "--reconciliation") reconciliations.Add(id);
            else if (args[index] == "--parent" && parent is null && id != assessment) parent = id;
            else throw new ConfigurationException("Use --reconciliation <guid> and at most one distinct --parent <guid>.");
        }
        if (reconciliations.Count > 16 || reconciliations.Distinct().Count() != reconciliations.Count || parent is not null && reconciliations.Count == 0)
            throw new ConfigurationException("Capture lineage requires a distinct set of 1 to 16 reconciliations.");
        return VerifiedReconciliationCommand.AssessRetainedAsync(Database(),assessment,publication,token,reconciliations.ToArray(),parent);
    }

    private static bool TryLedger(string text, out uint index) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index > 0;

    private static Task<int> PublishEvidenceAsync(Guid operation, string[] args, CancellationToken token)
    {
        Guid? parent = null;
        if (args is [.., "--parent", var id])
        {
            if (!Guid.TryParse(id, out var parentId) || parentId == Guid.Empty || parentId == operation)
                throw new ConfigurationException("Use a distinct valid parent publication ID.");
            parent = parentId;
            args = args[..^2];
        }
        if (operation == Guid.Empty || args.Length is < 1 or > 2 || args.Any(path => path.StartsWith("--", StringComparison.Ordinal)))
            throw new ConfigurationException("Use a nonempty operation ID and one or two retained evidence directories.");
        return VerificationEvidenceCommand.PublishAsync(new SqlVerificationStore(Database()), operation, parent, args, token);
    }

    private static string TestnetUrl(string endpoint) => endpoint switch
        {
            "ripple" => XrplTestnetTransport.RippleEndpoint,
            "labs" => XrplTestnetTransport.LabsEndpoint,
            "honeycluster" => XrplTestnetTransport.HoneyclusterEndpoint,
            _ => throw new ConfigurationException("Use a Testnet endpoint alias: ripple, labs or honeycluster.")
        };

    private static async Task<int> RunExperimentAsync(string endpoint, string account, uint first, uint last,
        string evidence, CancellationToken token)
    {
        var url = TestnetUrl(endpoint);
        try { XrplTestnetSession.ValidateScope(account, "XRP", null, first, last); }
        catch (ArgumentException ex) { throw new ConfigurationException(ex.Message); }
        return await LedgerExperimentCommand.RunAsync(url, account, first, last, evidence, token);
    }

    private static async Task<int> XrplAsync(string endpoint, uint? index, XrplRequest? request, CancellationToken cancellationToken)
    {
        var url = TestnetUrl(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(XrplTestnetSession.RunTimeout);
        using var client = XrplTestnetTransport.CreateClient();
        var session = new XrplTestnetSession(new XrplTestnetTransport(client, url));
        Console.WriteLine($"environment=XRPL-Testnet endpoint={url}");
        try
        {
            if (request is null)
            {
                var header = await session.InspectAsync(index, timeout.Token);
                Console.WriteLine($"network-id=1 validated-ledger={header.Index} hash={header.Hash} close={header.CloseTime:O}");
                return 0;
            }

            try { XrplTestnetSession.ValidateScope(request.Account, request.Currency, request.Issuer, request.First, request.Last); }
            catch (ArgumentException ex) { throw new ConfigurationException(ex.Message); }
            var store = new SqlCaptureStore(Database());
            var network = session.Network;
            var asset = request.Issuer is { } issuer ? AssetId.Issued(network, request.Currency, issuer) :
                AssetId.Native(network, request.Currency);
            var scope = new ReconciliationScope(new AccountAsset(new AccountId(network, request.Account), asset),
                new SequenceInterval(request.First, request.Last));
            WriteScope(scope);
            var run = await new DurableCapture(store, session).CaptureAsync(scope, cancellationToken: timeout.Token,
                runStarted: id => Console.WriteLine($"capture-run-id={id:D}"));
            var (opening, closing) = session.Boundaries!.Value;
            Console.WriteLine($"network-id=1 opening-ledger={opening.Index} opening-hash={opening.Hash} closing-ledger={closing.Index} closing-hash={closing.Hash}");
            Console.WriteLine($"opening-status={session.BalanceStatuses[opening.Index]} closing-status={session.BalanceStatuses[closing.Index]}");
            var (id, _) = await new DurableReconciliation(store, session).ReconcileAsync(run, timeout.Token,
                saving: operation => Console.WriteLine($"reconciliation-operation-id={operation:D}"));
            var persisted = await store.ReadReconciliationAsync(id, timeout.Token);
            Console.WriteLine($"reconciliation-id={id:D}");
            WriteReconciliation(persisted);
            Console.WriteLine("execution=completed independent-history-verification=unavailable");
            return 0;
        }
        catch (Exception ex) when (ex is OperationCanceledException or CaptureRunException &&
            timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Error(Failure, "XRPL Testnet run exceeded 120 seconds. Narrow the interval or check endpoint and SQL availability.");
        }
    }

    private static int ShowHelp()
    {
        Console.WriteLine(Help);
        return 0;
    }

    private static int Migrate(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = Database().Migrate();
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Successful)
            return Error(Failure, result.Error is SqlException sql
                ? $"Migration failed (SQL error {sql.Number})."
                : "Migration failed. Check access to ALGIEBA.AvklareRecon_Test.");
        Console.WriteLine("target=ALGIEBA.AvklareRecon_Test authentication=WindowsIntegrated");
        Console.WriteLine($"applied-scripts={result.Scripts.Count()}");
        foreach (var script in result.Scripts)
            Console.WriteLine($"script={script.Name}");
        return 0;
    }

    private static async Task<int> PreviewAsync(FixtureScenario scenario, CancellationToken cancellationToken)
    {
        var fixture = new OfflineFixture(Guid.NewGuid(), scenario);
        Console.WriteLine("data=synthetic mode=preview durable-evidence=absent");
        WriteScope(fixture.Scope);
        WriteReconciliation(await fixture.PreviewAsync(cancellationToken));
        return 0;
    }

    private static async Task<int> WorkflowAsync(FixtureScenario scenario, string output, CancellationToken cancellationToken)
    {
        var database = Database();
        var capture = new SqlCaptureStore(database);
        var workflow = Guid.NewGuid();
        var fixture = new OfflineFixture(workflow, scenario);
        Console.WriteLine("data=synthetic target=ALGIEBA.AvklareRecon_Test");
        Console.WriteLine($"workflow-id={workflow:D}");
        WriteScope(fixture.Scope);
        var run = await new DurableCapture(capture, fixture).CaptureAsync(fixture.Scope, fixture.Manifest, cancellationToken,
            runStarted: id => Console.WriteLine($"capture-run-id={id:D}"));

        var (reconciliationId, result) = await new DurableReconciliation(capture, fixture).ReconcileAsync(run, cancellationToken,
            saving: id => Console.WriteLine($"reconciliation-operation-id={id:D}"));
        Console.WriteLine($"reconciliation-id={reconciliationId:D}");
        WriteReconciliation(result);
        var request = fixture.Request(Guid.NewGuid(), reconciliationId);
        var eligibility = StatementEligibility.EvaluateEvidence(request, result);
        Console.WriteLine($"requested-classification={request.Classification} eligibility={eligibility}");

        if (eligibility == StatementEligibilityStatus.InsufficientHistory)
            return Error(Coverage, "History evidence prevents issuance at the requested classification.");
        if (eligibility == StatementEligibilityStatus.BalanceNotAgreed)
            return Error(Balance, "Balance discrepancy or unavailable agreement prevents issuance.");
        if (eligibility != StatementEligibilityStatus.Eligible)
            return Error(Failure, "Durable evidence is invalid for issuance.");

        Console.WriteLine($"statement-operation-id={request.OperationId:D}");
        var statement = await new SqlStatementStore(database).IssueAsync(request, cancellationToken);
        Console.WriteLine($"statement-id={statement.Id:D}");
        Console.WriteLine($"classification={statement.ClassificationLabel} classification-reason={statement.ClassificationReason}");
        return await EmitAsync(new SqlStatementArtifactStore(database), statement.Id, output, false, cancellationToken);
    }

    private static async Task<int> InspectAsync(string kind, Guid id, CancellationToken cancellationToken)
    {
        var database = Database();
        switch (kind)
        {
            case "reconciliation":
                var reconciliation = await new SqlCaptureStore(database).ReadReconciliationAsync(id, cancellationToken);
                Console.WriteLine($"reconciliation-id={id:D}");
                WriteScope(reconciliation.Capture.Scope);
                WriteReconciliation(reconciliation);
                break;
            case "statement":
                var statement = await new SqlStatementStore(database).ReadAsync(id, cancellationToken);
                Console.WriteLine($"statement-id={statement.Id:D} statement-number={statement.Number}");
                Console.WriteLine($"reconciliation-id={statement.Request.ReconciliationId:D} capture-run-id={statement.CaptureRunId:D}");
                Console.WriteLine($"classification={statement.ClassificationLabel} classification-reason={statement.ClassificationReason}");
                Console.WriteLine($"period-start={statement.Request.Period.Start:O} period-end={statement.Request.Period.End:O}");
                Console.WriteLine($"period-start-evidence={statement.Request.Period.StartEvidence.Value} period-end-evidence={statement.Request.Period.EndEvidence.Value}");
                Console.WriteLine($"transcript={statement.Transcript.Value} independent-manifest={statement.IndependentManifest?.Value ?? "unknown"}");
                WriteScope(statement.Request.Scope);
                WriteAssessments(statement.Coverage, statement.Balance);
                foreach (var entry in statement.Entries)
                    Console.WriteLine($"entry-sequence={entry.Sequence} record={entry.Movement.Id.Evidence.Value} component={entry.Movement.Id.Component} amount={entry.Movement.Quantity}");
                break;
            case "artifact":
                var artifact = await FindArtifactAsync(new SqlStatementArtifactStore(database), id, cancellationToken);
                if (artifact is null)
                    return Error(Failure, "No committed camt.053 artifact exists for this statement.");
                Console.WriteLine($"statement-id={id:D}");
                WriteArtifact(artifact);
                break;
        }
        return 0;
    }

    private static async Task<int> EmitAsync(SqlStatementArtifactStore store, Guid id, string output, bool onlyStored,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"delivery-statement-id={id:D}");
        StatementArtifact? artifact;
        if (onlyStored)
        {
            artifact = await FindArtifactAsync(store, id, cancellationToken);
            if (artifact is null)
                return Error(Failure, "No committed camt.053 artifact exists. Use emit with a configured XSD for first emission.");
        }
        else
        {
            try
            {
                artifact = await new StatementEmission(store, Camt053Renderer.Family, Camt053Renderer.Profile, Render)
                    .GetOrCreateAsync(id, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Artifact creation or retrieval did not complete for statement {id:D}. Inspect it before retrying emit.");
                throw;
            }
        }

        WriteArtifact(artifact);
        try
        {
            var delivery = await StatementEmission.DeliverAsync(artifact, output, cancellationToken);
            Console.WriteLine($"delivery={delivery.Outcome}");
            Console.WriteLine($"path={delivery.Path}");
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine($"Artifact is committed for statement {id:D}. Retry with reemit and a writable directory.");
            throw;
        }
    }

    private static async Task<StatementArtifact?> FindArtifactAsync(SqlStatementArtifactStore store, Guid id,
        CancellationToken cancellationToken)
    {
        var artifact = await store.FindAsync(id, Camt053Renderer.Family, cancellationToken);
        artifact?.Verify(id, Camt053Renderer.Family);
        return artifact;
    }

    private static byte[] Render(IssuedStatement statement)
    {
        var path = Environment.GetEnvironmentVariable(SchemaVariable);
        if (string.IsNullOrWhiteSpace(path))
            throw new ConfigurationException($"Set {SchemaVariable} to the locally pinned XSD for first emission.");
        if (!File.Exists(path))
            throw new ConfigurationException($"The local XSD configured by {SchemaVariable} could not be found.");
        try
        {
            return new Camt053Renderer(path).Render(statement);
        }
        catch (InvalidDataException)
        {
            throw new ConfigurationException($"The local XSD configured by {SchemaVariable} did not pass checksum verification.");
        }
    }

    private static CaptureDatabase Database()
    {
        var connection = Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration);
        if (string.IsNullOrWhiteSpace(connection))
            throw new ConfigurationException($"Set {CaptureDatabase.TestConfiguration} for Windows Integrated Authentication to ALGIEBA.AvklareRecon_Test.");
        try { return new CaptureDatabase(connection); }
        catch (ArgumentException)
        {
            throw new ConfigurationException("SQL configuration must use Windows Integrated Authentication to ALGIEBA.AvklareRecon_Test.");
        }
    }

    private static void WriteReconciliation(ReconciliationResult result)
    {
        WriteAssessments(result.Coverage, result.Balance);
        var coverage = result.Capture.Coverage;
        Console.WriteLine($"transcript={coverage?.Reference.Value ?? "unknown"} independent-manifest={coverage?.RecordSetBasis?.Reference.Value ?? "unknown"}");
    }

    private static void WriteScope(ReconciliationScope scope)
    {
        var account = scope.AccountAsset.Account;
        var asset = scope.AccountAsset.Asset;
        Console.WriteLine($"source={account.Network.Source} network={account.Network.Network} account={account.Value} asset={asset.Currency} issuer={asset.Issuer ?? "native"} interval={scope.Interval.First}..{scope.Interval.Last}");
    }

    private static void WriteAssessments(CoverageAssessment coverage, BalanceAssessment balance)
    {
        Console.WriteLine($"coverage={coverage.Status} coverage-reasons={coverage.Reasons}");
        Console.WriteLine($"balance={balance.Status} balance-reasons={balance.Reasons}");
        Console.WriteLine($"opening={Amount(balance.Opening?.Quantity)} movements={Amount(balance.CapturedMovementTotal)} calculated-closing={Amount(balance.CalculatedClosing)} observed-closing={Amount(balance.ObservedClosing?.Quantity)} discrepancy={SignedAmount(balance.Difference)}");
        Console.WriteLine($"opening-evidence={balance.Opening?.Evidence.Value ?? "unknown"} closing-evidence={balance.ObservedClosing?.Evidence.Value ?? "unknown"}");
    }

    private static string Amount(ExactQuantity? amount) => amount?.ToString() ?? "unknown";

    private static string SignedAmount(ExactQuantity? amount) =>
        amount is { } value && value.ToScaledInteger(ExactQuantity.MaxScale).Sign > 0 ? "+" + value : Amount(amount);

    private static void WriteArtifact(StatementArtifact artifact) =>
        Console.WriteLine($"artifact-family={artifact.Family} artifact-profile={artifact.Profile} filename={artifact.Filename} byte-length={artifact.ByteLength} sha256={artifact.Sha256}");

    private static bool TryId(string value, out Guid id) => Guid.TryParse(value, out id) && id != Guid.Empty;

    private static bool TryScenario(string value, out FixtureScenario scenario)
    {
        scenario = value switch
        {
            "baseline" => FixtureScenario.Baseline,
            "omissions" => FixtureScenario.Omissions,
            "no-manifest" => FixtureScenario.NoManifest,
            "wrong-opening" => FixtureScenario.WrongOpening,
            "missing-closing" => FixtureScenario.MissingClosing,
            "demo" => FixtureScenario.Demo,
            _ => (FixtureScenario)(-1)
        };
        return (int)scenario >= 0;
    }

    private static int Error(int exitCode, string message)
    {
        Console.Error.WriteLine(message);
        return exitCode;
    }

    private sealed class ConfigurationException(string message) : Exception(message);
}
