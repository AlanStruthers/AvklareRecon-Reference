using System.Globalization;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Web.Demonstration;

public enum SampleCondition { Baseline, MissingRecord, Discrepancy, MissingClosing }

public sealed record SampleWallet(string Role, ReconciliationResult Result,
    StatementEligibilityStatus VerifiedEligibility, StatementEligibilityStatus DemonstrationEligibility);

internal static class NativeXrpSample
{
    private static readonly SourceNetworkId Network = new("offline-walkthrough", "mission019-native-xrp");
    private static readonly AssetId Asset = AssetId.Native(Network, "XRP");
    private static readonly SamplePlan Plan = LoadPlan();
    private static readonly ExactQuantity Fee = ExactQuantity.Parse("10");
    public static IReadOnlyList<string> WalletRoles { get; } = Array.AsReadOnly(new[] { "A", "B" });
    public static string OpeningDrops => Plan.OpeningDrops;
    public static string PlanId => Plan.Id;
    public static IReadOnlyList<SampleStep> PaymentPlan { get; } = Array.AsReadOnly(Plan.Steps);

    public static string BaselinePath(string role) => $"/reconciliation?wallet={role}&period=all&condition=baseline";

    public static string ClosingDrops(string role) => ObservationDrops(role, 104);

    public static IReadOnlyList<SampleWallet> Reconcile(int period, SampleCondition condition)
    {
        if (period is < 0 or > 2 || !Enum.IsDefined(condition))
            throw new ArgumentOutOfRangeException(nameof(period), "Unsupported sample period or condition.");

        var interval = period switch
        {
            1 => new SequenceInterval(101, 102),
            2 => new SequenceInterval(103, 104),
            _ => new SequenceInterval(101, 104)
        };
        var selected = Plan.Steps.Select((step, index) => (Step: step, Record: new SourceRecord(Evidence(step.Id), 101 + index)))
            .Where(payment => interval.Contains(payment.Record.Sequence)).ToArray();
        var captured = condition == SampleCondition.MissingRecord ? selected[1..] : selected;
        var gaps = condition == SampleCondition.MissingRecord
            ? new[] { new SequenceInterval(selected[0].Record.Sequence, selected[0].Record.Sequence) } : [];

        return WalletRoles.Select(role =>
        {
            var scope = new ReconciliationScope(new(new AccountId(Network, role), Asset), interval);
            var evidence = new CoverageEvidence(scope, Evidence($"capture:{role}:{period}:{condition}"), interval,
                pagesExhausted: true, gaps.Length == 0 ? VerificationStatus.Unknown : VerificationStatus.Failed,
                VerificationStatus.Unknown, gaps);
            var history = new CapturedHistory(scope, captured.Select(payment => payment.Record),
                captured.SelectMany(payment => Movements(scope.AccountAsset, payment.Record.Id, payment.Step)), evidence);
            var opening = Observe(scope.AccountAsset, interval.OpeningBoundary, SampleCondition.Baseline);
            var closing = Observe(scope.AccountAsset, interval.Last, condition);
            var result = Reconciliation.Calculate(history, opening, closing);
            return new SampleWallet(role, result,
                StatementEligibility.EvaluateEvidence(scope, StatementClassification.Verified, result),
                StatementEligibility.EvaluateEvidence(scope, StatementClassification.Demonstration, result));
        }).ToArray();
    }

    private static IEnumerable<Movement> Movements(AccountAsset account, EvidenceId id, SampleStep step)
    {
        var quantity = ExactQuantity.Parse(step.AmountDrops);
        if (account.Account.Value == step.From)
        {
            yield return new(new MovementId(id, account, "Payment"), default(ExactQuantity) - quantity);
            yield return new(new MovementId(id, account, "Network fee"), default(ExactQuantity) - Fee);
        }
        else if (account.Account.Value == step.To)
        {
            yield return new(new MovementId(id, account, "Payment"), quantity);
        }
    }

    private static BalanceObservation? Observe(AccountAsset account, long sequence, SampleCondition condition)
    {
        if (account.Account.Value == "A" && condition == SampleCondition.MissingClosing)
            return null;

        // Fixture account state is a separate input. Captured movements never determine these values.
        var observed = ExactQuantity.Parse(ObservationDrops(account.Account.Value, sequence));
        if (account.Account.Value == "A" && condition == SampleCondition.Discrepancy)
            observed += ExactQuantity.Parse("1");
        return new(account, sequence, observed, Evidence($"balance:{account.Account.Value}:{sequence}:{condition}"));
    }

    private static string ObservationDrops(string role, long sequence) => (sequence, role) switch
        {
            (100, _) => Plan.OpeningDrops,
            (102, "A") => "8749980",
            (102, "B") => "11250000",
            (104, "A") => "9049970",
            (104, "B") => "10949990",
            _ => throw new InvalidOperationException("Unknown fixture balance boundary.")
        };

    private static EvidenceId Evidence(string value) => new(Network, value);

    private static SamplePlan LoadPlan()
    {
        using var stream = typeof(NativeXrpSample).Assembly.GetManifestResourceStream("Mission019.NativeXrpPlan.json")
            ?? throw new InvalidOperationException("The Mission 019 payment plan is missing.");
        var plan = JsonSerializer.Deserialize<SamplePlan>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The Mission 019 payment plan is empty.");
        if (plan.Id != "019a-native-xrp-v1" || plan.NetworkId != 1 ||
            !long.TryParse(plan.OpeningDrops, NumberStyles.None, CultureInfo.InvariantCulture, out var opening) || opening <= 0 ||
            plan.Steps is not { Length: 4 } || !plan.Steps.Select(step => step.Period).SequenceEqual([1, 1, 2, 2]) ||
            !plan.Steps.Select(step => step.Id).SequenceEqual(["P01", "P02", "P03", "P04"]) ||
            plan.Steps.Any(step => (step.From, step.To) is not (("A", "B") or ("B", "A")) ||
                !long.TryParse(step.AmountDrops, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0))
            throw new InvalidOperationException("The Mission 019 payment plan is incompatible with the fixture observations.");
        return plan;
    }

    private sealed record SamplePlan(string Id, int NetworkId, string OpeningDrops, SampleStep[] Steps);
    internal sealed record SampleStep(string Id, string From, string To, string AmountDrops, int Period);
}
