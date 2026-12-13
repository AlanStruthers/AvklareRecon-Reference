using System.Runtime.CompilerServices;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Cli;

internal sealed class OfflineFixture(Guid workflowId, FixtureScenario scenario) : ICapturePageSource, IBalanceObservationSource
{
    private static readonly SourceNetworkId Network = new("offline-fixture", "avklare-cli-usd-v1");
    private static readonly DateTimeOffset PeriodStart = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    // This independent catalog contains the offsetting source events that the simulated pages omit.
    private static readonly (string Name, int Sequence, string Quantity)[] OmittedHistory =
        [("offset-credit", 101, "7"), ("offset-debit", 102, "-7")];
    private readonly string _prefix = $"fixture-{workflowId:N}";
    private readonly FixtureScenario _scenario = scenario;

    internal ReconciliationScope Scope => new(new(new AccountId(Network, _prefix), AssetId.Native(Network, "USD")), new(101, 103));

    internal IndependentManifest? Manifest => _scenario switch
    {
        FixtureScenario.NoManifest or FixtureScenario.Demo => null,
        FixtureScenario.Omissions => new(Evidence("manifest"), OmittedHistory.Select(entry =>
            Evidence(FormattableString.Invariant($"{entry.Name}:{entry.Sequence}:{entry.Quantity}"))).ToArray()),
        _ => new(Evidence("manifest"), [Evidence("credit"), Evidence("debit")])
    };

    internal StatementClassification Classification => _scenario == FixtureScenario.Demo
        ? StatementClassification.Demonstration : StatementClassification.Verified;

    internal StatementRequest Request(Guid operationId, Guid reconciliationId) =>
        new(operationId, reconciliationId, Scope, Classification,
            new(PeriodStart, PeriodStart.AddDays(1), Evidence("utc-start"), Evidence("utc-end")),
            new("Synthetic USD fixture", workflowId.ToString("N"), "USD", 1, 2));

    internal async Task<ReconciliationResult> PreviewAsync(CancellationToken cancellationToken)
    {
        var postings = Postings();
        var history = new CapturedHistory(Scope, postings.Select(posting => posting.Record),
            postings.SelectMany(posting => posting.Movements));
        var opening = await GetAsync(Scope.AccountAsset, Scope.Interval.OpeningBoundary, cancellationToken);
        var closing = await GetAsync(Scope.AccountAsset, Scope.Interval.Last, cancellationToken);
        return Reconciliation.Calculate(history, opening, closing);
    }

    public async IAsyncEnumerable<CapturePage> ReadPagesAsync(ReconciliationScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (scope != Scope)
            throw new ArgumentException("The request does not match the fixture account and interval.");
        var postings = Postings();
        string? marker = null;
        foreach (var (rows, next) in postings.Length == 0
            ? new (RecordPosting[], string?)[] { ([], null) }
            : new (RecordPosting[], string?)[] { ([postings[0]], "page-2"), ([postings[1]], null) })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ids = rows.Select(row => row.Record.Id).ToArray();
            var raw = JsonSerializer.Serialize(new
            {
                fixture = _prefix, scope.Interval.First, scope.Interval.Last, marker, next,
                records = ids.Select(id => id.Value)
            });
            yield return new CapturePage(raw, marker, next, scope.Interval, [], ids, rows);
            marker = next;
        }
        await Task.CompletedTask;
    }

    public async Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken = default) =>
        (await ReadEvidenceAsync(accountAsset, sequence, cancellationToken)).Observation;

    public Task<BalanceEvidence> ReadEvidenceAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (accountAsset != Scope.AccountAsset || (sequence != 100 && sequence != 103))
            throw new ArgumentException("The request does not match a fixture balance boundary.");
        var quantity = (sequence, _scenario) switch
        {
            (100, FixtureScenario.WrongOpening) => "99",
            (100, _) => "100",
            (103, FixtureScenario.Omissions) => "100",
            (103, FixtureScenario.MissingClosing) => null,
            _ => "115"
        };
        var evidence = Evidence(sequence == 100 ? "opening" : "closing");
        var observation = quantity is null ? null : new BalanceObservation(accountAsset, sequence, ExactQuantity.Parse(quantity), evidence);
        return Task.FromResult(new BalanceEvidence(observation,
            JsonSerializer.Serialize(new { account = _prefix, sequence, quantity, evidence = evidence.Value })));
    }

    private RecordPosting[] Postings() => _scenario == FixtureScenario.Omissions ? [] :
        [Posting("credit", 101, "20"), Posting("debit", 103, "-5")];

    private RecordPosting Posting(string name, long sequence, string quantity)
    {
        var id = Evidence(name);
        var raw = JsonSerializer.Serialize(new { account = _prefix, record = id.Value, sequence, currency = "USD", quantity });
        return new(new SourceRecord(id, sequence), raw,
            [new Movement(new MovementId(id, Scope.AccountAsset, "booked"), ExactQuantity.Parse(quantity))]);
    }

    private EvidenceId Evidence(string suffix) => new(Network, $"{_prefix}:{suffix}");
}

internal enum FixtureScenario { Baseline, Omissions, NoManifest, WrongOpening, MissingClosing, Demo }
