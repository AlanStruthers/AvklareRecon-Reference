using System.Data;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed partial class SqlCaptureTests
{
    private SqlStatementStore Statements => new(_database);

    [SqlFact]
    public async Task StatementFreezesExactFactsOrderAndRenderingInputs()
    {
        var scope = new ReconciliationScope(new AccountAsset(Scope.AccountAsset.Account, AssetId.Issued(_network, "USD", "issuer ")), Scope.Interval);
        var first = StatementPosting(scope, "a", "0.000006");
        var second = StatementPosting(scope, "z", "0.000006");
        var request = await StatementRequestAsync(scope, [second, first], "0", "0.000012");
        var statement = await Statements.IssueAsync(request, Ct);
        Assert.Equal(request, statement.Request);
        Assert.Equal("Verified", statement.ClassificationLabel);
        Assert.Equal("IndependentHistoryAndBalanceAgreement", statement.ClassificationReason);
        Assert.Equal(new[] { "a", "z" }, statement.Entries.Select(e => e.Movement.Id.Evidence.Value));
        Assert.All(statement.Entries, entry =>
        {
            Assert.True(entry.RecordId > 0);
            Assert.Equal(101, entry.Sequence);
            Assert.Equal(scope.AccountAsset, entry.Movement.Id.AccountAsset);
            Assert.Equal(Q("0.000006"), entry.Movement.Quantity);
        });
        Assert.Equal(new[] { Q("0.00001"), Q("0") }, statement.PresentedMovements().ToArray());
        Assert.Equal(Q("0"), statement.Balance.Opening!.Quantity);
        Assert.Equal("balance-100-0", statement.Balance.Opening.Evidence.Value);
        Assert.Equal("balance-103-0.000012", statement.Balance.ObservedClosing!.Evidence.Value);
        Assert.Equal(Q("0.000012"), statement.Balance.CalculatedClosing);
        Assert.Equal(Q("0.000012"), statement.Balance.CapturedMovementTotal);
        Assert.Equal(Q("0"), statement.Balance.Difference);
        Assert.Equal(CoverageStatus.Complete, statement.Coverage.Status);
        Assert.Equal("statement-manifest", statement.IndependentManifest!.Value);
        Assert.Equal($"capture-run:{statement.CaptureRunId:D}", statement.Transcript.Value);
        Assert.NotEqual(Guid.Empty, statement.OpeningObservationId);
        Assert.NotEqual(Guid.Empty, statement.ClosingObservationId);
        Assert.Equal(TimeSpan.Zero, statement.IssuedAt.Offset);

        var late = StatementPosting(scope, "late", "-1e-30");
        await StatementRequestAsync(scope, [first, second, late], "0", (Q("0.000012") + Q("-1e-30")).ToString());
        var changed = request with { Rendering = request.Rendering with { AccountName = "New", AccountCode = "New Code" } };
        await Assert.ThrowsAsync<SqlException>(() => Statements.IssueAsync(changed, Ct));
        var latest = await Statements.ReadAsync(statement.Id, Ct);
        AssertSnapshot(statement, latest);
        foreach (var sql in new[]
        {
            "UPDATE statement.Snapshot SET Metadata = N'{}' WHERE StatementId = @Id",
            "DELETE statement.Snapshot WHERE StatementId = @Id"
        })
            Assert.Equal(51200, (await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync(sql, new { statement.Id }))).Number);
        AssertSnapshot(statement, await Statements.ReadAsync(statement.Id, Ct));

        var wrongIssuer = new ReconciliationScope(
            new AccountAsset(scope.AccountAsset.Account, AssetId.Issued(_network, "USD", "issuer")), scope.Interval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(request with { Scope = wrongIssuer }, Ct));
        var other = await StatementRequestAsync(wrongIssuer, [StatementPosting(wrongIssuer, "precise", "-1e-30")], "0", "-1e-30");
        Assert.Equal(Q("-1e-30"), Assert.Single((await Statements.IssueAsync(other, Ct)).Entries).Movement.Quantity);
    }

    [SqlFact]
    public async Task DemonstrationRequiresAnAuthorizedOfflineNetworkAndKeepsItsLabel()
    {
        var offline = new SourceNetworkId("offline-fixture", _network.Network);
        var scope = ScopeFor(offline, "account");
        var verified = await StatementRequestAsync(scope, [], "100", "100", independent: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(verified, Ct));
        var demo = verified with { Classification = StatementClassification.Demonstration };
        Assert.Equal(51205, (await Assert.ThrowsAsync<SqlException>(() => Statements.IssueAsync(demo, Ct))).Number);
        await AllowDemoAsync(offline);

        var issued = await Statements.IssueAsync(demo, Ct);
        Assert.Equal("Demonstration", issued.ClassificationLabel);
        Assert.Equal("IndependentRecordSetAbsent", issued.ClassificationReason);
        Assert.Equal(CoverageStatus.Unknown, issued.Coverage.Status);
        Assert.Empty(issued.Entries);
        AssertSnapshot(issued, await Statements.ReadAsync(issued.Id, Ct));
        var eligibleVerified = await StatementRequestAsync(scope, [], "100", "100");
        var promotion = eligibleVerified with { PredecessorId = issued.Id, ReplacementReason = "Cannot promote" };
        Assert.Equal(51206, (await Assert.ThrowsAsync<SqlException>(() => Statements.IssueAsync(promotion, Ct))).Number);

        var mainnet = new SourceNetworkId("xrpl", "mainnet-" + _network.Network);
        var mainnetRequest = await StatementRequestAsync(ScopeFor(mainnet, "account"), [], "100", "100", independent: false);
        await AllowDemoAsync(mainnet); // Allowlist membership alone cannot enable a ledger source.
        Assert.Equal(51205, (await Assert.ThrowsAsync<SqlException>(() =>
            Statements.IssueAsync(mainnetRequest with { Classification = StatementClassification.Demonstration }, Ct))).Number);
    }

    [SqlFact]
    public async Task StatementRejectsIneligibleCaptureAndObservationEvidence()
    {
        var omissions = Manifest("omitted", Posting("plus", 101, "0.000007"), Posting("minus", 102, "-0.000007"));
        var omitted = await new DurableCapture(Store, new OfflinePages(Page([]))).CaptureAsync(Scope, omissions);
        var gap = await FailCaptureAsync(null, Page([]) with { KnownGaps = [new(102, 102)] });
        var unmapped = Posting("mapped", 101, "0");
        var mapping = await FailCaptureAsync(null, Page([unmapped]) with { Postings = FailingMapping(unmapped) });
        foreach (var run in new[] { omitted, gap, mapping })
        {
            var (id, result) = await ReconcileAsync(run, "100", "100");
            Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
            foreach (var classification in new[] { StatementClassification.Verified, StatementClassification.Demonstration })
                await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(
                    StatementRequestFor(Scope, id) with { Classification = classification }, Ct));
        }

        var plus = Posting("positive", 101, "20");
        var minus = Posting("negative", 103, "-5");
        var correct = await StatementRequestAsync(Scope, [plus, minus], "100", "115");
        var issued = await Statements.IssueAsync(correct, Ct);
        foreach (var (opening, closing) in new (string?, string?)[] { ("99", "115"), ("100", "114"), (null, "115"), ("100", null) })
        {
            var (id, _) = await ReconcileAsync(issued.CaptureRunId, opening, closing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(StatementRequestFor(Scope, id), Ct));
        }
        var persisted = await Store.ReadReconciliationAsync(correct.ReconciliationId, Ct);
        var matching = persisted.Balance.Opening!;
        var wrong = new BalanceObservation(matching.AccountAsset, matching.Sequence + 1, matching.Quantity, matching.Evidence);
        var forged = persisted with { Balance = persisted.Balance with { Opening = wrong } };
        var forgedId = Guid.NewGuid();
        await Store.SaveReconciliationAsync(forgedId, issued.CaptureRunId, forged, null, null, Ct);
        var forgedRequest = StatementRequestFor(Scope, forgedId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(forgedRequest, Ct));
        Assert.Equal(51204, (await Assert.ThrowsAsync<SqlException>(() => IssueDirectAsync(forgedRequest))).Number);

        var openRun = await Store.StartAsync(Scope, null, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReconcileAsync(openRun, "100", "100"));
        var movedScope = new ReconciliationScope(Scope.AccountAsset, new SequenceInterval(102, 103));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Statements.IssueAsync(correct with { Scope = movedScope }, Ct));
    }

    [SqlFact]
    public async Task IssuanceAndSupersessionAreAtomicAndSerializeConflicts()
    {
        var request = await StatementRequestAsync(Scope, [], "100", "100");
        var identical = await Task.WhenAll(Statements.IssueAsync(request, Ct), Statements.IssueAsync(request, Ct));
        var original = identical[0];
        AssertSnapshot(original, identical[1]);
        AssertSnapshot(original, await Statements.IssueAsync(request, Ct)); // Committed with lost acknowledgement.
        await AssertError(51203, request with { Rendering = request.Rendering with { AccountName = "Fixture " } });
        await AssertError(51207, request with { OperationId = Guid.NewGuid() });
        var sequenceOverlap = await StatementRequestAsync(new(Scope.AccountAsset, new(103, 105)), [], "100", "100");
        await AssertError(51207, sequenceOverlap with { Period = sequenceOverlap.Period with
        {
            Start = sequenceOverlap.Period.End, End = sequenceOverlap.Period.End.AddDays(1)
        } });
        var timeOverlap = await StatementRequestAsync(new(Scope.AccountAsset, new(105, 107)), [], "100", "100");
        await AssertError(51207, timeOverlap);

        var adjacent = timeOverlap with
        {
            OperationId = Guid.NewGuid(),
            Period = timeOverlap.Period with { Start = request.Period.End, End = request.Period.End.AddDays(1) }
        };
        var competingIssue = await Task.WhenAll(
            TryIssue(adjacent, 51207),
            TryIssue(adjacent with { OperationId = Guid.NewGuid(), Rendering = adjacent.Rendering with { AccountCode = "Alternative" } }, 51207));
        Assert.Single(competingIssue.OfType<IssuedStatement>());

        var replacement = request with { OperationId = Guid.NewGuid(), PredecessorId = original.Id, ReplacementReason = "Correct account name",
            Rendering = request.Rendering with { AccountName = "Corrected" } };
        await AssertError(51206, replacement with { Period = replacement.Period with { End = replacement.Period.End.AddTicks(1) } });
        await _lease.ExecuteAsync("""
            CREATE TRIGGER statement.IntegrationRejectInsert ON statement.Snapshot AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE JSON_VALUE(Metadata, '$.AccountName') = 'force-rollback')
                    THROW 51299, 'Integration rollback probe.', 1;
            END;
            """);
        try
        {
            await AssertError(51299, replacement with { Rendering = replacement.Rendering with { AccountName = "force-rollback" } });
            Assert.True(await Statements.IsActiveAsync(original.Id, Ct));
            Assert.Equal(0, await _lease.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM statement.Snapshot WHERE PredecessorId = @Id", new { original.Id }));
        }
        finally
        {
            await _lease.ExecuteAsync("DROP TRIGGER statement.IntegrationRejectInsert");
        }

        var competitor = replacement with { OperationId = Guid.NewGuid(), ReplacementReason = "Alternative correction" };
        var winners = await Task.WhenAll(TryIssue(replacement, 51206), TryIssue(competitor, 51206));
        var winner = Assert.Single(winners.OfType<IssuedStatement>());
        Assert.Equal(original.Id, winner.Request.PredecessorId);
        Assert.True(winner.Number > original.Number);
        Assert.False(await Statements.IsActiveAsync(original.Id, Ct));
        Assert.True(await Statements.IsActiveAsync(winner.Id, Ct));
        AssertSnapshot(original, await Statements.ReadAsync(original.Id, Ct));
        AssertSnapshot(winner, await Statements.IssueAsync(winner.Request, Ct));
        AssertSnapshot(original, await Statements.IssueAsync(request, Ct));
        await AssertError(51203, request with { PredecessorId = winner.Id, ReplacementReason = "Cycle" });

        async Task<IssuedStatement?> TryIssue(StatementRequest candidate, int expectedConflict)
        {
            try { return await Statements.IssueAsync(candidate, Ct); }
            catch (SqlException ex) when (ex.Number == expectedConflict) { return null; }
        }

        async Task AssertError(int number, StatementRequest candidate) =>
            Assert.Equal(number, (await Assert.ThrowsAsync<SqlException>(() => Statements.IssueAsync(candidate, Ct))).Number);
    }

    private Task AllowDemoAsync(SourceNetworkId network) => _lease.ExecuteAsync("""
        INSERT statement.OfflineDemoNetwork
        SELECT NetworkId FROM capture.Network WHERE SourceKey = @Source AND NetworkKey = @Network
        """, new { Source = Key(network.Source), Network = Key(network.Network) });

    [SqlFact]
    public async Task DirectIssuanceRejectsMalformedMetadataBeforeInsertion()
    {
        var request = await StatementRequestAsync(Scope, [], "100", "100");
        const string valid = """{"StartEvidence":"start","EndEvidence":"end","AccountName":"Fixture","AccountCode":"AC","AssetCode":"XRP","Version":1,"DecimalPlaces":5}""";
        string Change(string original, string replacement) => valid.Replace(original, replacement, StringComparison.Ordinal);

        foreach (var malformed in new[]
        {
            "[]", "[{}]", "{}",
            Change("\"start\"", "42"), Change("\"end\"", "null"),
            Change("\"Fixture\"", "true"), Change("\"AC\"", "{}"), Change("\"XRP\"", "[]"),
            Change("\"Fixture\"", "\"\\t\\u00a0\\u2003\""),
            Change("\"Fixture\"", "\"\\ud800\""), Change("\"Fixture\"", "\"\\udc00\""),
            Change("\"Fixture\"", $"\"{new string('x', 257)}\""),
            Change("\"StartEvidence\":\"start\",", ""),
            Change("\"Version\":1", "\"Version\":\"1\""), Change("\"Version\":1", "\"Version\":2"),
            Change("\"Version\":1", "\"Version\":1e0"), Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":5.0"),
            Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":-1"), Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":129"),
            Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":2147483648"),
            Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":null"),
            Change("\"DecimalPlaces\":5", "\"DecimalPlaces\":5,\"DecimalPlaces\":5"),
            Change("\"AccountName\"", "\"accountName\""), Change("\"AccountName\"", "\"AccountName \""),
            valid.Insert(1, """ "Version":1, """), valid.Insert(1, """ "\u0056ersion":1, """),
            valid.Insert(1, """ "Requester":"not supported", """),
            valid.Insert(1, """ "ReplacementReason":"unexpected", """),
            valid.Insert(1, """ "ReplacementReason":{}, """)
        })
            await AssertRejected(request, malformed);

        await AssertRejected(request, Change("\"AccountName\"", """ "AccountName\u0000" """.Trim()), 547);

        var boundary = Change("\"Fixture\"", $"\"{new string('x', 254)}\\ud83d\\ude00\"")
            .Replace("\"DecimalPlaces\":5", "\"DecimalPlaces\":128", StringComparison.Ordinal);
        await IssueDirectAsync(request, boundary.Insert(1, """ "ReplacementReason":null, """));
        var original = await Statements.ReadAsync(request.OperationId, Ct);
        Assert.Equal(256, original.Request.Rendering.AccountName.Length);
        Assert.EndsWith("\U0001F600", original.Request.Rendering.AccountName);
        Assert.Equal(128, original.Request.Rendering.DecimalPlaces);

        var replacement = request with { OperationId = Guid.NewGuid(), PredecessorId = original.Id };
        foreach (var reason in new[] { "", """ "ReplacementReason":null, """, """ "ReplacementReason":true, """,
            """ "ReplacementReason":"\u3000", """, $"\"ReplacementReason\":\"{new string('x', 257)}\"," })
        {
            await AssertRejected(replacement, valid.Insert(1, reason));
            Assert.True(await Statements.IsActiveAsync(original.Id, Ct));
        }
        await IssueDirectAsync(replacement, valid.Insert(1, """ "ReplacementReason":"Verified correction", """));
        Assert.Equal("Verified correction", (await Statements.ReadAsync(replacement.OperationId, Ct)).Request.ReplacementReason);
        Assert.False(await Statements.IsActiveAsync(original.Id, Ct));

        async Task AssertRejected(StatementRequest candidate, string metadata, int number = 51202)
        {
            using var json = System.Text.Json.JsonDocument.Parse(metadata);
            Assert.Equal(number, (await Assert.ThrowsAsync<SqlException>(() => IssueDirectAsync(candidate, metadata))).Number);
            Assert.Equal(0, await _lease.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM statement.Snapshot WHERE StatementId = @OperationId", new { candidate.OperationId }));
        }
    }

    private Task IssueDirectAsync(StatementRequest request, string? metadata = null)
    {
        var account = request.Scope.AccountAsset.Account;
        return _lease.ExecuteAsync("statement.Issue", new
        {
            StatementId = request.OperationId, request.ReconciliationId, Classification = (byte)request.Classification,
            SourceKey = Key(account.Network.Source), NetworkKey = Key(account.Network.Network), AccountKey = Key(account.Value),
            CurrencyKey = Key("XRP"), IssuerKey = Array.Empty<byte>(), request.Scope.Interval.First, request.Scope.Interval.Last,
            PeriodStart = request.Period.Start, PeriodEnd = request.Period.End, request.PredecessorId,
            Metadata = metadata ?? """{"StartEvidence":"start","EndEvidence":"end","AccountName":"Fixture","AccountCode":"AC","AssetCode":"XRP","Version":1,"DecimalPlaces":5}"""
        }, commandType: CommandType.StoredProcedure);
    }

    private async Task<StatementRequest> StatementRequestAsync(ReconciliationScope scope, RecordPosting[] postings,
        string opening, string closing, bool independent = true)
    {
        var network = scope.AccountAsset.Account.Network;
        var manifest = independent ? new IndependentManifest(new EvidenceId(network, "statement-manifest"),
            postings.Select(posting => posting.Record.Id).Distinct().ToArray()) : null;
        var run = await new DurableCapture(Store, new OfflinePages(Page(postings) with { ReturnedInterval = scope.Interval }))
            .CaptureAsync(scope, manifest);
        var o = new BalanceObservation(scope.AccountAsset, scope.Interval.OpeningBoundary, Q(opening),
            new EvidenceId(network, $"balance-{scope.Interval.OpeningBoundary}-{opening}"));
        var z = new BalanceObservation(scope.AccountAsset, scope.Interval.Last, Q(closing),
            new EvidenceId(network, $"balance-{scope.Interval.Last}-{closing}"));
        var (id, _) = await new DurableReconciliation(Store, new StatementBalances(o, z)).ReconcileAsync(run, Ct);
        return StatementRequestFor(scope, id);
    }

    private static StatementRequest StatementRequestFor(ReconciliationScope scope, Guid reconciliation)
    {
        var network = scope.AccountAsset.Account.Network;
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(123);
        return new(Guid.NewGuid(), reconciliation, scope, StatementClassification.Verified,
            new StatementPeriod(start, start.AddDays(1), new EvidenceId(network, "start-evidence"), new EvidenceId(network, "end-evidence")),
            new StatementRendering("Fixture", "AC", scope.AccountAsset.Asset.Currency, 1, 5));
    }

    private static RecordPosting StatementPosting(ReconciliationScope scope, string value, string amount)
    {
        var id = new EvidenceId(scope.AccountAsset.Account.Network, value);
        return new(new SourceRecord(id, scope.Interval.First), "raw-" + value,
            [new Movement(new MovementId(id, scope.AccountAsset, "booked"), Q(amount))]);
    }

    private static void AssertSnapshot(IssuedStatement expected, IssuedStatement actual)
    {
        Assert.Equal(expected with { Entries = [] }, actual with { Entries = [] });
        Assert.Equal(expected.Entries.ToArray(), actual.Entries.ToArray());
    }

    private sealed class StatementBalances(BalanceObservation opening, BalanceObservation closing) : IBalanceObservationSource
    {
        public Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken) =>
            Task.FromResult<BalanceObservation?>(sequence == opening.Sequence ? opening : closing);
    }
}
