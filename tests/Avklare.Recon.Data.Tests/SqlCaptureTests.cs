using System.Data;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Avklare.Recon.Data.Tests;

public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)))
            Skip = $"Set {CaptureDatabase.TestConfiguration} to run against the authorized SQL Server.";
    }
}

public sealed class TargetGuardTests
{
    [Fact]
    public void RejectsPersistentDatabaseBeforeOpeningAnyConnection()
    {
        Assert.Throws<ArgumentException>(() => new CaptureDatabase(
            "Server=ALGIEBA;Database=AvklareRecon;Integrated Security=true"));
        Assert.Throws<ArgumentException>(() => new CaptureDatabase(
            "Server=other;Database=AvklareRecon_Test;Integrated Security=true"));
        Assert.Throws<ArgumentException>(() => new CaptureDatabase(
            "Server=ALGIEBA;Database=AvklareRecon_Test"));
    }
}

public sealed partial class SqlCaptureTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly CaptureDatabase _database = new(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)!);
    private readonly SourceNetworkId _network = new("fixture", Guid.NewGuid().ToString("N"));
    private SqlConnection _lease = null!;
    private SqlCaptureStore Store => new(_database);
    private static CancellationToken Ct => CancellationToken.None;
    private ReconciliationScope Scope => ScopeFor(_network, "account");

    public async Task InitializeAsync()
    {
        _lease = await _database.OpenAsync();
        try
        {
            await _lease.ExecuteAsync("""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = 'AvklareCaptureIntegration',
                    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 30000;
                IF @result < 0 THROW 51099, 'Unable to serialize SQL integration tests.', 1;
                """);
            var schemaAlreadyExists = await _lease.ExecuteScalarAsync<int?>("SELECT SCHEMA_ID('capture')");
            var migration = _database.Migrate();
            if (!migration.Successful)
            {
                output.WriteLine(migration.Error?.ToString());
                if (migration.Error is SqlException sqlError)
                    foreach (SqlError error in sqlError.Errors)
                        output.WriteLine($"SQL {error.Number} at line {error.LineNumber}, procedure {error.Procedure}: {error.Message}");
            }
            Assert.True(migration.Successful, migration.Error?.ToString());
            if (schemaAlreadyExists is null)
                Assert.Equal(17, migration.Scripts.Count());
            output.WriteLine("Validated SQL target ALGIEBA.AvklareRecon_Test using Windows Integrated Authentication.");
            foreach (var script in migration.Scripts)
                output.WriteLine("Applied " + script.Name);
            var rerun = _database.Migrate();
            Assert.True(rerun.Successful, rerun.Error?.ToString());
            Assert.Empty(rerun.Scripts);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        if (_lease is not null)
        {
            try
            {
                if (_lease.State == ConnectionState.Open)
                    await _lease.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource = 'AvklareCaptureIntegration', @LockOwner = 'Session'");
            }
            finally
            {
                await _lease.DisposeAsync();
                _lease = null!;
            }
        }
    }

    [SqlFact]
    public async Task InterruptedOverlappingAndConcurrentReplayAndStableReconciliation()
    {
        var plus = Posting("plus", 101, "0.000020");
        var minus = Posting("minus", 103, "-0.000005");
        var expected = Manifest("complete", plus, minus);
        var interrupted = await Store.StartAsync(Scope, expected, Ct);
        await Store.AppendPageAsync(interrupted, 1, Page([plus], next: "more"), Ct);
        await Store.PostAsync(interrupted, plus, Ct);
        // Simulate an abrupt stop before any finalization or failure handler runs.
        Assert.Equal(1, await NetworkRecordCountAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.ReadHistoryAsync(interrupted, Ct));
        Assert.Equal(0, await CheckpointsAsync());
        var run = await StartWithPageAsync(expected, plus, minus);
        var overlap = await StartWithPageAsync(expected, plus, minus);
        await Task.WhenAll(Store.PostAsync(run, plus, Ct), Store.PostAsync(overlap, plus, Ct), Store.PostAsync(run, plus, Ct));
        await Task.WhenAll(Store.PostAsync(run, minus, Ct), Store.PostAsync(overlap, minus, Ct));
        await Task.WhenAll(Store.FinalizeAsync(run, Ct), Store.FinalizeAsync(overlap, Ct));
        await Store.PostAsync(run, plus, Ct); // Lost acknowledgement after commit.
        await Store.FinalizeAsync(run, Ct);
        Assert.Equal(1, await CheckpointsAsync());

        var changed = plus.Movements[0];
        var extra = new Movement(new MovementId(plus.Record.Id, Scope.AccountAsset, "extra"), Q("1"));
        RecordPosting[] conflicts =
        [
            plus with { RawPayload = plus.RawPayload + "\0" },
            plus with { Record = new SourceRecord(plus.Record.Id, 102) },
            plus with { Movements = [new Movement(changed.Id, Q("0.000021"))] },
            plus with { Movements = [] },
            plus with { Movements = [changed, extra] }
        ];
        foreach (var conflict in conflicts)
            Assert.Equal(51005, (await Assert.ThrowsAsync<SqlException>(() => Store.PostAsync(run, conflict, Ct))).Number);

        var history = await Store.ReadHistoryAsync(run, Ct);
        Assert.Equal(2, history.Records.Length);
        Assert.Equal(2, history.Movements.Length);
        Assert.Equal(2, await NetworkRecordCountAsync());
        var correct = await ReconcileAsync(run, "0.000100", "0.000115");
        Assert.Equal(CoverageStatus.Complete, correct.Result.Coverage.Status);
        Assert.Equal(BalanceStatus.Agree, correct.Result.Balance.Status);
        Assert.Equal(Q("0.000015"), correct.Result.Balance.CapturedMovementTotal);

        var wrong = await ReconcileAsync(run, "0.000099", "0.000115");
        Assert.Equal(CoverageStatus.Complete, wrong.Result.Coverage.Status);
        Assert.Equal(BalanceStatus.Disagree, wrong.Result.Balance.Status);
        Assert.Equal(Q("0.000114"), wrong.Result.Balance.CalculatedClosing);
        Assert.Equal(Q("0.000001"), wrong.Result.Balance.Difference);
        var missing = await ReconcileAsync(run, "0.000100", null);
        Assert.Equal(BalanceStatus.Unknown, missing.Result.Balance.Status);
        Assert.Equal(BalanceReason.MissingClosing, missing.Result.Balance.Reasons);
        Assert.Null((await Store.ReadReconciliationAsync(missing.Id)).Balance.ObservedClosing);
        var missingEvidence = await _lease.QuerySingleAsync<byte[]>("""
            SELECT ClosingEvidencePayload FROM capture.Reconciliation WHERE ReconciliationId = @Id
            """, new { missing.Id });
        Assert.Equal("offline-balance:103:unavailable", System.Text.Encoding.Unicode.GetString(missingEvidence));

        var late = Posting("late", 102, "0.000002");
        await new DurableCapture(Store, new OfflinePages(Page([plus, late, minus]))).CaptureAsync(Scope);
        var reloaded = await Store.ReadReconciliationAsync(wrong.Id);
        Assert.Equal(wrong.Result.Balance, reloaded.Balance);
        Assert.Equal(wrong.Result.Coverage, reloaded.Coverage);
        Assert.Equal(history.Records.ToArray(), reloaded.Capture.Records.ToArray());
        Assert.Equal(history.Movements.ToArray(), reloaded.Capture.Movements.ToArray());
        Assert.Equal(expected.Reference, reloaded.Capture.Coverage!.RecordSetBasis!.Reference);
        Assert.Equal(plus.RawPayload, await RawRecordAsync(plus));
    }

    [SqlFact]
    public async Task MismatchedObservationsKeepTheirActualProvenanceAndAssessment()
    {
        var run = await new DurableCapture(Store, new OfflinePages(Page([])))
            .CaptureAsync(Scope, Manifest("observation-provenance"));
        var expected = Scope.AccountAsset;
        var otherNetwork = new SourceNetworkId("other-source", "other-network");
        var cases = new (AccountAsset Asset, long SequenceOffset)[]
        {
            (new AccountAsset(new AccountId(_network, expected.Account.Value + " "), expected.Asset), 0),
            (new AccountAsset(expected.Account, AssetId.Issued(_network, expected.Asset.Currency, "actual-issuer ")), 0),
            (new AccountAsset(new AccountId(otherNetwork, expected.Account.Value), AssetId.Native(otherNetwork, expected.Asset.Currency)), 0),
            (expected, 1)
        };
        foreach (var (asset, offset) in cases)
        {
            foreach (var isOpening in new[] { true, false })
            {
                var opening = isOpening ? Observation(asset, 100 + offset) : Observation(expected, 100);
                var closing = isOpening ? Observation(expected, 103) : Observation(asset, 103 + offset);
                var (id, original) = await new DurableReconciliation(Store, new SuppliedObservations(opening, closing))
                    .ReconcileAsync(run, Ct);
                var reloaded = await Store.ReadReconciliationAsync(id);
                Assert.Equal(CoverageStatus.Complete, reloaded.Coverage.Status);
                Assert.Equal(original.Coverage, reloaded.Coverage);
                Assert.Equal(original.Balance, reloaded.Balance);
                Assert.Equal(opening, reloaded.Balance.Opening);
                Assert.Equal(closing, reloaded.Balance.ObservedClosing);
                Assert.Equal(BalanceStatus.Unknown, reloaded.Balance.Status);
                Assert.Equal(isOpening ? BalanceReason.OpeningIdentityMismatch : BalanceReason.ClosingIdentityMismatch,
                    reloaded.Balance.Reasons);
                Assert.Equal(isOpening ? (ExactQuantity?)null : opening.Quantity, reloaded.Balance.CalculatedClosing);
                Assert.Null(reloaded.Balance.Difference);
            }
        }

        static BalanceObservation Observation(AccountAsset asset, long sequence) =>
            new(asset, sequence, Q("0.000100"), new EvidenceId(asset.Account.Network, $"evidence-{sequence} "));
    }

    [SqlFact]
    public async Task ProcedureRollsBackAfterEvidenceInsertAndConflictingWritersConverge()
    {
        var record = Posting("rollback", 101, "1");
        var run = await StartWithPageAsync(null, record);
        var failureKey = Convert.ToHexString(Payload(record.Record.Id.Value).Append((byte)1).ToArray());
        await _lease.ExecuteAsync($"""
            CREATE TRIGGER capture.IntegrationRejectMovement ON capture.Movement AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted i JOIN capture.Record r ON r.RecordId = i.RecordId
                    WHERE r.RecordKey = 0x{failureKey})
                    THROW 51100, 'Integration rollback probe.', 1;
            END;
            """);
        try
        {
            Assert.Equal(51100, (await Assert.ThrowsAsync<SqlException>(() => Store.PostAsync(run, record, Ct))).Number);
            Assert.Equal(0, await NetworkRecordCountAsync());
            Assert.Equal(0, await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM capture.Member WHERE RunId = @run", new { run }));
        }
        finally
        {
            await _lease.ExecuteAsync("DROP TRIGGER capture.IntegrationRejectMovement");
        }

        var other = await StartWithPageAsync(null, record);
        var conflict = record with { RawPayload = "conflicting payload", Movements = [new(record.Movements[0].Id, Q("2"))] };
        var outcomes = await Task.WhenAll(AttemptAsync(run, record), AttemptAsync(other, conflict));
        Assert.Contains(0, outcomes);
        Assert.Contains(51005, outcomes);
        var winner = outcomes[0] == 0 ? run : other;
        var loser = outcomes[0] == 0 ? other : run;
        await Store.FinalizeAsync(winner, Ct);
        Assert.Equal(51008, (await Assert.ThrowsAsync<SqlException>(() => Store.FinalizeAsync(loser, Ct))).Number);
        await Store.FailAsync(loser, "Conflicting write", Ct);
        Assert.Empty((await Store.ReadHistoryAsync(loser, Ct)).Movements);
        var posted = Assert.Single((await Store.ReadHistoryAsync(winner, Ct)).Movements);
        Assert.Equal(outcomes[0] == 0 ? Q("1") : Q("2"), posted.Quantity);
        Assert.Equal(1, await NetworkRecordCountAsync());

        async Task<int> AttemptAsync(Guid id, RecordPosting value)
        {
            try { await Store.PostAsync(id, value, Ct); return 0; }
            catch (SqlException ex) { return ex.Number; }
        }
    }

    [SqlFact]
    public async Task ExactEncodingAndOrdinalIdentitiesSurviveSqlBoundary()
    {
        var max = "-" + new string('9', 256) + "." + new string('9', 128);
        var min = "0." + new string('0', 127) + "1";
        var record = Posting("Record", 101, "0.000001");
        var account = Scope.AccountAsset.Account;
        var issuedA = new AccountAsset(account, AssetId.Issued(_network, "USD", "issuer"));
        var issuedB = new AccountAsset(account, AssetId.Issued(_network, "USD", "issuer "));
        var differentAccount = ScopeFor(_network, "Account").AccountAsset;
        var complete = record with
        {
            Movements = [.. record.Movements, Move(issuedA, "exponent", "-1e-30"), Move(issuedB, "maximum", max),
                Move(differentAccount, "minimum", min)]
        };
        foreach (var (scope, quantity) in new[] { (Scope, "0.000001"), (new(issuedA, Scope.Interval), "-1e-30"),
            (new(issuedB, Scope.Interval), max), (new(differentAccount, Scope.Interval), min) })
        {
            var run = await new DurableCapture(Store, new OfflinePages(Page([complete]))).CaptureAsync(scope);
            Assert.Equal(Q(quantity), Assert.Single((await Store.ReadHistoryAsync(run, Ct)).Movements).Quantity);
        }

        var second = Posting("Record ", 103, "1");
        var invalid = Posting("other", 101, "1e256");
        var runWithInvalid = await StartWithPageAsync(null, second, invalid);
        await Store.PostAsync(runWithInvalid, second, Ct);
        await Assert.ThrowsAsync<OverflowException>(() => Store.PostAsync(runWithInvalid, invalid, Ct));
        Assert.Equal(2, await NetworkRecordCountAsync());

        var differentNetwork = new SourceNetworkId(_network.Source, _network.Network.ToUpperInvariant());
        var otherScope = ScopeFor(differentNetwork, "account");
        var otherId = new EvidenceId(differentNetwork, record.Record.Id.Value);
        var otherRecord = new RecordPosting(new SourceRecord(otherId, 101), "different raw",
            [new(new MovementId(otherId, otherScope.AccountAsset, "balance"), Q("5"))]);
        var otherRun = await new DurableCapture(Store, new OfflinePages(Page([otherRecord]))).CaptureAsync(otherScope);
        Assert.Equal(Q("5"), Assert.Single((await Store.ReadHistoryAsync(otherRun, Ct)).Movements).Quantity);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Store.StartAsync(ScopeFor(_network, new string('x', 129)), null, Ct));

        foreach (var text in new[] { "+1", "01", "-0", "1.0", "1e-30", "1 ", "1\0", "\uFF11", "0." + new string('1', 129), new string('9', 257) })
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => PostDirectAsync(runWithInvalid, invalid, text));
            Assert.Equal(51004, error.Number);
        }
        Assert.Equal(2, await NetworkRecordCountAsync());
        Assert.Equal(51008, (await Assert.ThrowsAsync<SqlException>(() => Store.FinalizeAsync(runWithInvalid, Ct))).Number);
        Assert.Equal(0, await CheckpointsAsync());

        Movement Move(AccountAsset asset, string component, string value) =>
            new(new MovementId(record.Record.Id, asset, component), Q(value));
    }

    [SqlFact]
    public async Task CoverageDistinguishesOmissionsUnknownGapsCyclesAndValidEmptyInterval()
    {
        var plus = Posting("omitted-plus", 101, "0.000007");
        var minus = Posting("omitted-minus", 102, "-0.000007");
        var manifest = Manifest("independent-omissions", plus, minus);
        var omitted = await new DurableCapture(Store, new OfflinePages(Page([]))).CaptureAsync(Scope, manifest);
        var disagreesWithManifest = (await ReconcileAsync(omitted, "0.000100", "0.000100")).Result;
        Assert.Equal(CoverageStatus.Incomplete, disagreesWithManifest.Coverage.Status);
        Assert.True(disagreesWithManifest.Coverage.Reasons.HasFlag(CoverageReason.SourceRecordsMissing));
        Assert.Equal(BalanceStatus.Agree, disagreesWithManifest.Balance.Status);
        var unverified = await new DurableCapture(Store, new OfflinePages(Page([]))).CaptureAsync(Scope);
        var unknown = (await ReconcileAsync(unverified, "0.000100", "0.000100")).Result;
        Assert.Equal(CoverageStatus.Unknown, unknown.Coverage.Status);
        Assert.True(unknown.Capture.Coverage!.PagesExhausted);
        Assert.Equal(VerificationStatus.Verified, unknown.Capture.Coverage.DurableCapture);

        var gap = await FailCaptureAsync(manifest, Page([]) with { KnownGaps = [new(102, 102)] });
        var gapResult = (await ReconcileAsync(gap, "0.000100", "0.000100")).Result;
        Assert.True(gapResult.Coverage.Reasons.HasFlag(CoverageReason.KnownHistoryGap));
        Assert.Equal(BalanceStatus.Agree, gapResult.Balance.Status);
        var cycle = await FailCaptureAsync(null, Page([], next: "a"), Page([], "a", "a"), Page([], "a"));
        Assert.False((await Store.ReadHistoryAsync(cycle, Ct)).Coverage!.PagesExhausted);
        await FailCaptureAsync(null, Page([]) with { ReturnedInterval = new(101, 102) });
        await FailCaptureAsync(manifest, Page([plus]) with { Postings = [] });
        var invalidMapping = await FailCaptureAsync(manifest, Page([plus, minus]) with { Postings = FailingMapping(plus) });
        Assert.Single((await Store.ReadHistoryAsync(invalidMapping, Ct)).Records);
        Assert.Contains("unsupported fixture", await _lease.QuerySingleAsync<string>(
            "SELECT Diagnostic FROM capture.Run WHERE RunId = @invalidMapping", new { invalidMapping }));
        Assert.Equal(0, await CheckpointsAsync());

        var empty = await new DurableCapture(Store, new OfflinePages(Page([]))).CaptureAsync(Scope, Manifest("verified-empty"));
        var complete = (await ReconcileAsync(empty, "0.000100", "0.000100")).Result;
        Assert.Equal(CoverageStatus.Complete, complete.Coverage.Status);
        Assert.Empty(complete.Capture.Records);
        Assert.Equal(1, await CheckpointsAsync());

        var wider = new ReconciliationScope(Scope.AccountAsset, new(101, 104));
        await new DurableCapture(Store, new OfflinePages(Page([]) with { ReturnedInterval = wider.Interval }))
            .CaptureAsync(wider, Manifest("verified-wider"));
        await new DurableCapture(Store, new OfflinePages(Page([]))).CaptureAsync(Scope, Manifest("verified-overlap"));
        Assert.Equal(104L, await _lease.ExecuteScalarAsync<long>("""
            SELECT cp.LastSequence FROM capture.CaptureCheckpoint cp JOIN capture.Network n ON cp.NetworkId = n.NetworkId
            WHERE n.NetworkKey = @networkKey
            """, new { networkKey = Key(_network.Network) }));
    }

    [SqlFact]
    public async Task OfflineXrplPagePostsCompleteMovementSetAcrossAccountsAndKeepsRawEvidence()
    {
        var raw = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "xrp-payment.json"), Ct);
        const long ledger = 21562896;
        var payer = new ReconciliationScope(ScopeFor(_network, "fixture-sender").AccountAsset, new(ledger, ledger));
        var payee = new ReconciliationScope(ScopeFor(_network, "fixture-receiver").AccountAsset, payer.Interval);
        var senderTransport = new XrplFixtureTransport(raw, "fixture-sender");
        var receiverTransport = new XrplFixtureTransport(raw, "fixture-receiver");
        var senderRun = await new DurableCapture(Store, new XrplHistorySource(senderTransport)).CaptureAsync(payer);
        var receiverRun = await new DurableCapture(Store, new XrplHistorySource(receiverTransport)).CaptureAsync(payee);
        var sender = await Store.ReadHistoryAsync(senderRun, Ct);
        var receiver = await Store.ReadHistoryAsync(receiverRun, Ct);
        Assert.Equal(2, sender.Movements.Length);
        Assert.Equal(Q("-10.000010"), Reconciliation.Calculate(sender, null, null).Balance.CapturedMovementTotal);
        Assert.Equal(Q("10"), Assert.Single(receiver.Movements).Quantity);
        Assert.Equal(1, await NetworkRecordCountAsync());
        Assert.Equal(VerificationStatus.Unknown, sender.Coverage!.SourceRecordSet);
        Assert.Equal(senderTransport.Response, await PagePayloadAsync(senderRun));
    }

    private async Task PostDirectAsync(Guid run, RecordPosting posting, string text)
    {
        using var table = new DataTable();
        foreach (var column in new[] { "AccountKey", "CurrencyKey", "IssuerKey", "ComponentKey" })
            table.Columns.Add(column, typeof(byte[]));
        table.Columns.Add("Quantity", typeof(string));
        table.Rows.Add(Key("account"), Key("XRP"), Array.Empty<byte>(), Key("balance"), text);
        await _lease.ExecuteAsync("capture.PostRecord", new
        {
            RunId = run, RecordKey = Key(posting.Record.Id.Value), posting.Record.Sequence,
            RawPayload = Payload(posting.RawPayload), SourceKey = Key(_network.Source), NetworkKey = Key(_network.Network),
            Movements = table.AsTableValuedParameter("capture.Movements")
        }, commandType: CommandType.StoredProcedure);
    }

    private async Task<Guid> StartWithPageAsync(IndependentManifest? manifest, params RecordPosting[] postings)
    {
        var id = await Store.StartAsync(Scope, manifest, Ct);
        await Store.AppendPageAsync(id, 1, Page(postings), Ct);
        return id;
    }

    private async Task<Guid> FailCaptureAsync(IndependentManifest? manifest, params CapturePage[] pages) =>
        (await Assert.ThrowsAsync<CaptureRunException>(() =>
            new DurableCapture(Store, new OfflinePages(pages)).CaptureAsync(Scope, manifest))).Run;

    private Task<(Guid Id, ReconciliationResult Result)> ReconcileAsync(Guid run, string? opening, string? closing) =>
        new DurableReconciliation(Store, new Observations(opening, closing)).ReconcileAsync(run, Ct);

    private Task<int> CheckpointsAsync() => _lease.ExecuteScalarAsync<int>("""
        SELECT COUNT(*) FROM capture.CaptureCheckpoint c JOIN capture.Network n ON n.NetworkId = c.NetworkId WHERE n.NetworkKey = @key
        """, new { key = Key(_network.Network) });

    private Task<int> NetworkRecordCountAsync() => _lease.ExecuteScalarAsync<int>("""
        SELECT COUNT(*) FROM capture.Record r JOIN capture.Network n ON n.NetworkId = r.NetworkId WHERE n.NetworkKey = @key
        """, new { key = Key(_network.Network) });

    private async Task<string> RawRecordAsync(RecordPosting posting) => System.Text.Encoding.Unicode.GetString(
        await _lease.QuerySingleAsync<byte[]>("""
            SELECT r.RawPayload FROM capture.Record r JOIN capture.Network n ON n.NetworkId = r.NetworkId
            WHERE n.NetworkKey = @network AND r.RecordKey = @record
            """, new { network = Key(_network.Network), record = Key(posting.Record.Id.Value) }));

    private async Task<string> PagePayloadAsync(Guid run) => System.Text.Encoding.Unicode.GetString(
        await _lease.QuerySingleAsync<byte[]>("SELECT RawPayload FROM capture.Page WHERE RunId = @run", new { run }));

    private RecordPosting Posting(string id, long sequence, string quantity)
    {
        var record = new SourceRecord(new EvidenceId(_network, id), sequence);
        return new(record, "raw:" + id, [new(new MovementId(record.Id, Scope.AccountAsset, "balance"), Q(quantity))]);
    }

    private CapturePage Page(RecordPosting[] postings, string? request = null, string? next = null) =>
        new("offline-page", request, next, Scope.Interval, [], postings.Select(p => p.Record.Id).ToArray(), postings);

    private IndependentManifest Manifest(string reference, params RecordPosting[] records) =>
        new(new EvidenceId(_network, reference), records.Select(record => record.Record.Id).ToArray());

    private static ExactQuantity Q(string value) => ExactQuantity.Parse(value);
    private static byte[] Payload(string value) => System.Text.Encoding.Unicode.GetBytes(value);
    private static byte[] Key(string value) => [.. Payload(value), 1];
    private static ReconciliationScope ScopeFor(SourceNetworkId network, string account) =>
        new(new(new AccountId(network, account), AssetId.Native(network, "XRP")), new(101, 103));

    private static IEnumerable<RecordPosting> FailingMapping(RecordPosting first)
    {
        yield return first;
        throw new NotSupportedException("unsupported fixture mapping");
    }

    private sealed class OfflinePages(params CapturePage[] pages) : ICapturePageSource
    {
        public async IAsyncEnumerable<CapturePage> ReadPagesAsync(ReconciliationScope scope,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            foreach (var page in pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return page;
            }
        }
    }

    private sealed class Observations(string? opening, string? closing) : IBalanceObservationSource
    {
        public Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken)
        {
            var text = sequence == 100 ? opening : closing;
            return Task.FromResult(text is null ? null : new BalanceObservation(accountAsset, sequence, Q(text),
                new EvidenceId(accountAsset.Account.Network, $"balance-{sequence}-{text}")));
        }

        public async Task<BalanceEvidence> ReadEvidenceAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken)
        {
            var observation = await GetAsync(accountAsset, sequence, cancellationToken);
            return new(observation, $"offline-balance:{sequence}:{(sequence == 100 ? opening : closing) ?? "unavailable"}");
        }
    }

    private sealed class SuppliedObservations(BalanceObservation opening, BalanceObservation closing) : IBalanceObservationSource
    {
        public Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken) =>
            Task.FromResult<BalanceObservation?>(sequence == 100 ? opening : closing);
    }

    private sealed class XrplFixtureTransport(string raw, string account) : IXrplTransport
    {
        public string Response { get; } =
            $$$"""{"result":{"status":"success","account":"{{{account}}}","validated":true,"ledger_index_min":21562896,"ledger_index_max":21562896,"transactions":[{{{raw}}}]}}""";

        public Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken)
        {
            Assert.Equal("account_tx", request["method"]!.GetValue<string>());
            return Task.FromResult(Response);
        }
    }
}
