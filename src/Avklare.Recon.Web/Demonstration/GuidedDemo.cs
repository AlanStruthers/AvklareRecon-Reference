using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;

namespace Avklare.Recon.Web.Demonstration;

internal sealed record GuidedFunding(string Role, Guid OperationId, Guid WalletId, long Version, string Address,
    string Generation, Guid Epoch, int Pass, string TransactionHash, string LedgerHash, long LedgerIndex,
    string DeliveredDrops, string EvidenceHash);

internal sealed record FixturePayment(string Id, string Step, long Sequence, string From, string To, string AmountDrops, string FeeDrops);
internal sealed record FixtureAccountState(string Role, long Sequence, string Drops);
internal sealed record FixturePage(long First, long Last, bool Exhausted, FixturePayment[] Records);
internal sealed record GuidedAssessment(string Role, CoverageStatus History, BalanceStatus Agreement, string? Difference,
    string? CalculatedClosing, StatementEligibilityStatus Verified, StatementEligibilityStatus Demonstration);
internal sealed record GuidedCapture(string Contract, Guid RunId, string PlanId, FixturePage Page,
    FixtureAccountState[] Observations, GuidedAssessment[] Reconciliation);
internal sealed record GuidedResult(Guid RunId, DateTime RecordedUtc, GuidedFunding[] Funding,
    IReadOnlyList<FixturePayment> Payments, IReadOnlyList<SampleWallet> Wallets);

// The guided runner has no custody, HTTP, payment submission or financial-store dependency.
internal sealed class GuidedDemo(IGuidedDemoStore store)
{
    private const string Contract = "guided-xrp-fixture-v1";
    private const long First = 101, Last = 104;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task RunAsync(PortfolioActor actor, Guid runId, Guid a, Guid b, Guid epoch, CancellationToken token)
    {
        if (runId == Guid.Empty || a == Guid.Empty || b == Guid.Empty || a == b || epoch == Guid.Empty)
            throw new ArgumentException("A demonstration run and two distinct funding receipts are required.");
        var prepared = await store.PrepareDemoAsync(actor, runId, a, b, epoch, token);
        var funding = ReadFunding(prepared.FundingInputs, prepared.FundingHash, a, b);
        if (funding.Any(input => input.Epoch != epoch))
            throw new InvalidDataException("The fixture funding generation changed.");
        if (prepared.AlreadySealed)
            return;
        token.ThrowIfCancellationRequested();
        var capture = Simulate(runId, funding);
        await store.SealDemoAsync(actor, runId, a, b, epoch, prepared.FundingHash,
            JsonSerializer.Serialize(capture, Json), token);
    }

    public Task<IReadOnlyList<DemoCaptureRow>> ReadAsync(PortfolioActor actor, Guid? run, CancellationToken token) =>
        store.ReadDemoAsync(actor, run, token);

    public static GuidedResult Replay(DemoCaptureRow row)
    {
        var funding = ReadFunding(row.FundingInputs, row.FundingHash, row.FundingA, row.FundingB);
        var stored = Read<GuidedCapture>(row.Capture, row.CaptureHash, 16384);
        if (stored.Contract != Contract || stored.RunId != row.RunId ||
            !string.Equals(row.Capture, JsonSerializer.Serialize(Simulate(row.RunId, funding), Json), StringComparison.Ordinal))
            throw new InvalidDataException("Retained fixture evidence does not reproduce.");
        return new(row.RunId, row.RecordedUtc, funding, stored.Page.Records, Reconcile(stored, funding));
    }

    private static GuidedCapture Simulate(Guid run, GuidedFunding[] funding)
    {
        var ledger = new FixtureLedger(run, funding);
        var capture = new GuidedCapture(Contract, run, NativeXrpSample.PlanId, ledger.ReadHistory(), ledger.ReadBalances(), []);
        var findings = Reconcile(capture, funding).Select(wallet => new GuidedAssessment(wallet.Role, wallet.Result.Coverage.Status,
            wallet.Result.Balance.Status, wallet.Result.Balance.Difference?.ToString(),
            wallet.Result.Balance.CalculatedClosing?.ToString(), wallet.VerifiedEligibility, wallet.DemonstrationEligibility));
        return capture with { Reconciliation = findings.ToArray() };
    }

    private static SampleWallet[] Reconcile(GuidedCapture capture, GuidedFunding[] funding)
    {
        var network = new SourceNetworkId("offline-guided", capture.RunId.ToString("N"));
        var asset = AssetId.Native(network, "XRP");
        var interval = new SequenceInterval(capture.Page.First, capture.Page.Last);
        EvidenceId Evidence(string value) => new(network, value);
        var records = capture.Page.Records.Select(row => new SourceRecord(Evidence(row.Id), row.Sequence)).ToArray();

        return funding.Select(input =>
        {
            var account = new AccountAsset(new AccountId(network, input.Address), asset);
            var scope = new ReconciliationScope(account, interval);
            var movements = new List<Movement>();
            foreach (var (row, record) in capture.Page.Records.Zip(records))
            {
                var quantity = ExactQuantity.Parse(row.AmountDrops);
                var from = input.Role == row.From;
                movements.Add(new(new MovementId(record.Id, account, "Payment"), from ? default(ExactQuantity) - quantity : quantity));
                if (from)
                    movements.Add(new(new MovementId(record.Id, account, "Network fee"), ExactQuantity.Parse("-" + row.FeeDrops)));
            }
            // Sealed mock transcripts stay outside the financial capture and trust contracts.
            var coverage = new CoverageEvidence(scope, Evidence("mock-page:" + input.Role), interval, capture.Page.Exhausted,
                VerificationStatus.Unknown, VerificationStatus.Unknown, []);
            BalanceObservation Observe(long sequence)
            {
                var observed = capture.Observations.Single(row => row.Role == input.Role && row.Sequence == sequence);
                return new(account, sequence, ExactQuantity.Parse(observed.Drops), Evidence($"mock-state:{input.Role}:{sequence}"));
            }
            var result = Reconciliation.Calculate(new CapturedHistory(scope, records, movements, coverage),
                Observe(interval.OpeningBoundary), Observe(interval.Last));
            return new SampleWallet(input.Role, result,
                StatementEligibility.EvaluateEvidence(scope, StatementClassification.Verified, result),
                StatementEligibility.EvaluateEvidence(scope, StatementClassification.Demonstration, result));
        }).ToArray();
    }

    private static GuidedFunding[] ReadFunding(string payload, byte[] hash, Guid a, Guid b)
    {
        var inputs = Read<GuidedFunding[]>(payload, hash, 8192);
        if (inputs is not [{ } first, { } last] || first.Role != "A" || last.Role != "B" ||
            first.OperationId != a || last.OperationId != b || a == b || first.WalletId == last.WalletId ||
            first.Address == last.Address || first.Epoch != last.Epoch || first.Generation != last.Generation ||
            inputs.Any(input => input.OperationId == Guid.Empty || input.WalletId == Guid.Empty || input.Epoch == Guid.Empty ||
                string.IsNullOrWhiteSpace(input.Generation) || string.IsNullOrWhiteSpace(input.Address) || input.Version < 1 ||
                input.Pass is < 1 or > 2 || input.LedgerIndex < 2 ||
                !HashText(input.EvidenceHash) || !HashText(input.TransactionHash) || !HashText(input.LedgerHash) ||
                !long.TryParse(input.DeliveredDrops, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) ||
                amount is < 10_000_000 or > 100_000_000_000_000_000))
            throw new InvalidDataException("The retained funding evidence does not match the two fixture wallets.");
        return inputs;
    }

    private static T Read<T>(string payload, byte[] hash, int limit)
    {
        if (payload.Length > limit / 2 || hash is not { Length: 32 } ||
            !SHA256.HashData(Encoding.Unicode.GetBytes(payload)).AsSpan().SequenceEqual(hash))
            throw new InvalidDataException("Guided demonstration evidence digest mismatch.");
        return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new InvalidDataException("Missing guided demonstration evidence.");
    }

    private static bool HashText(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F');

    private sealed class FixtureLedger(Guid run, GuidedFunding[] funding)
    {
        public FixturePage ReadHistory() => new(First, Last, true, NativeXrpSample.PaymentPlan
            .Select((step, index) => new FixturePayment($"{run:N}:{step.Id}", step.Id, First + index,
                step.From, step.To, step.AmountDrops, "10")).ToArray());

        // The historical state response is independent of the captured mock transaction page.
        public FixtureAccountState[] ReadBalances() => funding.SelectMany(input =>
        {
            var closing = ExactQuantity.Parse(input.DeliveredDrops) + ExactQuantity.Parse(NativeXrpSample.ClosingDrops(input.Role)) -
                ExactQuantity.Parse(NativeXrpSample.OpeningDrops);
            return new FixtureAccountState[]
            {
                new(input.Role, First - 1, input.DeliveredDrops),
                new(input.Role, Last, closing.ToString())
            };
        }).ToArray();
    }
}
