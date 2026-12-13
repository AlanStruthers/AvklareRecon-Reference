using System.Collections.Immutable;
using System.Numerics;

namespace Avklare.Recon.Core;

public enum StatementClassification : byte { Verified = 1, Demonstration = 2 }

public sealed record StatementPeriod(DateTimeOffset Start, DateTimeOffset End, EvidenceId StartEvidence, EvidenceId EndEvidence);

public sealed record StatementRendering(string AccountName, string AccountCode, string AssetCode, int Version, int DecimalPlaces);

public sealed record StatementRequest(Guid OperationId, Guid ReconciliationId, ReconciliationScope Scope,
    StatementClassification Classification, StatementPeriod Period, StatementRendering Rendering,
    Guid? PredecessorId = null, string? ReplacementReason = null);

public sealed record StatementEntry(long RecordId, long Sequence, Movement Movement);

public sealed record IssuedStatement(StatementRequest Request, long Number, DateTimeOffset IssuedAt,
    Guid CaptureRunId, string ClassificationReason, CoverageAssessment Coverage, BalanceAssessment Balance,
    EvidenceId Transcript, EvidenceId? IndependentManifest, Guid OpeningObservationId, Guid ClosingObservationId,
    ImmutableArray<StatementEntry> Entries)
{
    public Guid Id => Request.OperationId;
    public Guid? BindingAssessmentId { get; init; }
    public string ClassificationLabel => Request.Classification switch
    {
        StatementClassification.Verified => "Verified",
        StatementClassification.Demonstration => "Demonstration",
        _ => throw new InvalidOperationException("Unknown statement classification.")
    };

    /// <summary>Presentation v1 rounds each running balance to even, then derives entries by difference.</summary>
    public ImmutableArray<ExactQuantity> PresentedMovements()
    {
        if (Request.Rendering.Version != 1)
            throw new InvalidOperationException("Unsupported statement rendering version.");
        var quantity = Balance.Opening!.Quantity;
        var previous = Round(quantity, Request.Rendering.DecimalPlaces);
        var entries = ImmutableArray.CreateBuilder<ExactQuantity>(Entries.Length);
        foreach (var entry in Entries)
        {
            quantity += entry.Movement.Quantity;
            var next = Round(quantity, Request.Rendering.DecimalPlaces);
            entries.Add(next - previous);
            previous = next;
        }
        return entries.MoveToImmutable();
    }

    public ExactQuantity PresentedOpening => Round(Balance.Opening!.Quantity, Request.Rendering.DecimalPlaces);

    public ExactQuantity PresentedClosing => Round(Balance.ObservedClosing!.Quantity, Request.Rendering.DecimalPlaces);

    private static ExactQuantity Round(ExactQuantity value, int places)
    {
        var units = value.ToScaledInteger(ExactQuantity.MaxScale);
        var divisor = BigInteger.Pow(10, ExactQuantity.MaxScale - places);
        var whole = BigInteger.DivRem(units, divisor, out var remainder);
        var midpoint = (2 * BigInteger.Abs(remainder)).CompareTo(divisor);
        if (midpoint > 0 || (midpoint == 0 && !whole.IsEven))
            whole += units.Sign;
        return ExactQuantity.FromScaledInteger(whole, places);
    }
}
