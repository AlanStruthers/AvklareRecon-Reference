using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

/// <summary>Supplies a bounded snapshot and any evidence that supports its coverage assessment.</summary>
public interface ICaptureEvidenceSource
{
    Task<CapturedHistory> GetAsync(ReconciliationScope scope, CancellationToken cancellationToken = default);
}

/// <summary>A historical observation and any raw evidence returned by the source.</summary>
public sealed record BalanceEvidence(BalanceObservation? Observation, string? RawPayload = null);

/// <summary>Reads a balance independently of the captured movements. A missing observation is returned as null.</summary>
public interface IBalanceObservationSource
{
    Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken = default);

    async Task<BalanceEvidence> ReadEvidenceAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken) =>
        new(await GetAsync(accountAsset, sequence, cancellationToken));
}

public interface IReconcileAccount
{
    Task<ReconciliationResult> ReconcileAsync(ReconciliationScope scope, CancellationToken cancellationToken = default);
}
