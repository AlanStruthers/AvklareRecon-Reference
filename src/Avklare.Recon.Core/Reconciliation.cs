namespace Avklare.Recon.Core;

/// <summary>Independently observed account balance after processing the specified sequence.</summary>
public sealed record BalanceObservation
{
    public BalanceObservation(AccountAsset accountAsset, long sequence, ExactQuantity quantity, EvidenceId evidence)
    {
        AccountAsset = accountAsset ?? throw new ArgumentNullException(nameof(accountAsset));
        Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (evidence.Network != accountAsset.Account.Network)
            throw new ArgumentException("Balance evidence must belong to the account's source network.", nameof(evidence));

        Sequence = sequence;
        Quantity = quantity;
    }

    public AccountAsset AccountAsset { get; }
    public long Sequence { get; }
    public ExactQuantity Quantity { get; }
    public EvidenceId Evidence { get; }
}

public enum BalanceStatus
{
    Unknown,
    Agree,
    Disagree
}

[Flags]
public enum BalanceReason
{
    None = 0,
    MissingOpening = 1,
    MissingClosing = 2,
    ClosingDifference = 4,
    OpeningIdentityMismatch = 8,
    ClosingIdentityMismatch = 16
}

public sealed record BalanceAssessment(
    ReconciliationScope Scope,
    BalanceStatus Status,
    BalanceReason Reasons,
    BalanceObservation? Opening,
    BalanceObservation? ObservedClosing,
    ExactQuantity CapturedMovementTotal,
    ExactQuantity? CalculatedClosing,
    ExactQuantity? Difference);

public sealed record ReconciliationResult(CapturedHistory Capture, CoverageAssessment Coverage, BalanceAssessment Balance);

public static class Reconciliation
{
    public static ReconciliationResult Calculate(
        CapturedHistory capture,
        BalanceObservation? opening,
        BalanceObservation? closing)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var scope = capture.Scope;
        var total = capture.Movements.Aggregate(default(ExactQuantity), (sum, movement) => sum + movement.Quantity);
        var openingReason = opening is null ? BalanceReason.MissingOpening :
            Matches(opening, scope.AccountAsset, scope.Interval.OpeningBoundary) ? BalanceReason.None : BalanceReason.OpeningIdentityMismatch;
        var closingReason = closing is null ? BalanceReason.MissingClosing :
            Matches(closing, scope.AccountAsset, scope.Interval.Last) ? BalanceReason.None : BalanceReason.ClosingIdentityMismatch;
        var reasons = openingReason | closingReason;
        ExactQuantity? calculatedClosing = openingReason == BalanceReason.None ? opening!.Quantity + total : null;
        var difference = closingReason == BalanceReason.None ? closing!.Quantity - calculatedClosing : null;

        var status = BalanceStatus.Unknown;
        if (difference is { } amount)
        {
            status = amount == default ? BalanceStatus.Agree : BalanceStatus.Disagree;
            if (status == BalanceStatus.Disagree)
                reasons |= BalanceReason.ClosingDifference;
        }

        var balance = new BalanceAssessment(scope, status, reasons, opening, closing, total, calculatedClosing, difference);
        return new(capture, HistoryCoverage.Assess(capture), balance);
    }

    private static bool Matches(BalanceObservation observation, AccountAsset accountAsset, long sequence) =>
        observation.AccountAsset == accountAsset && observation.Sequence == sequence;
}
