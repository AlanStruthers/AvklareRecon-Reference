using System.Collections.Immutable;

namespace Avklare.Recon.Core;

public sealed record SourceRecord(EvidenceId Id, long Sequence)
{
    public EvidenceId Id { get; } = Id ?? throw new ArgumentNullException(nameof(Id));
    public long Sequence { get; } = Sequence;
}

public sealed record Movement(MovementId Id, ExactQuantity Quantity)
{
    public MovementId Id { get; } = Id ?? throw new ArgumentNullException(nameof(Id));
    public ExactQuantity Quantity { get; } = Quantity;
}

/// <summary>A snapshot for one account, asset and interval. Each movement must reference a captured record.</summary>
public sealed class CapturedHistory
{
    public CapturedHistory(
        ReconciliationScope scope,
        IEnumerable<SourceRecord> records,
        IEnumerable<Movement> movements,
        CoverageEvidence? coverage = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Records = [.. records];
        Movements = [.. movements];
        Coverage = coverage;

        var recordIds = new HashSet<EvidenceId>();
        foreach (var record in Records)
        {
            if (record.Id.Network != scope.AccountAsset.Account.Network || !scope.Interval.Contains(record.Sequence))
                throw new ArgumentException("Source record is outside the reconciliation network or interval.", nameof(records));

            if (!recordIds.Add(record.Id))
                throw new ArgumentException($"Duplicate source record identity '{record.Id.Value}'.", nameof(records));
        }

        var movementIds = new HashSet<MovementId>();
        foreach (var movement in Movements)
        {
            if (movement.Id.AccountAsset != scope.AccountAsset || !recordIds.Contains(movement.Id.Evidence))
                throw new ArgumentException("Movement must match the account and asset and reference a captured record.", nameof(movements));

            if (!movementIds.Add(movement.Id))
                throw new ArgumentException($"Duplicate movement identity '{movement.Id}'.", nameof(movements));
        }

        if (coverage is not null &&
            (coverage.Scope != scope || coverage.Reference.Network != scope.AccountAsset.Account.Network ||
                coverage.KnownGaps.Any(gap => !scope.Interval.Contains(gap))))
            throw new ArgumentException("Coverage evidence must apply to this scope and its gaps must be within the requested interval.", nameof(coverage));
    }

    public ReconciliationScope Scope { get; }
    public ImmutableArray<SourceRecord> Records { get; }
    public ImmutableArray<Movement> Movements { get; }
    public CoverageEvidence? Coverage { get; }
}
