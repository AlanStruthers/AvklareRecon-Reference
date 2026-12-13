using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

public sealed record RecordPosting(SourceRecord Record, string RawPayload, IReadOnlyList<Movement> Movements);

public sealed record CapturePage(
    string RawPayload,
    string? RequestMarker,
    string? NextMarker,
    SequenceInterval ReturnedInterval,
    IReadOnlyList<SequenceInterval> KnownGaps,
    IReadOnlyList<EvidenceId> RecordIds,
    IEnumerable<RecordPosting> Postings);

public interface ICapturePageSource
{
    IAsyncEnumerable<CapturePage> ReadPagesAsync(ReconciliationScope scope, CancellationToken cancellationToken = default);
}

public sealed record IndependentManifest(EvidenceId Reference, IReadOnlyCollection<EvidenceId> Records);

public interface IDurableCaptureStore
{
    Task<Guid> StartAsync(ReconciliationScope scope, IndependentManifest? manifest, CancellationToken cancellationToken);
    Task AppendPageAsync(Guid run, int page, CapturePage evidence, CancellationToken cancellationToken);
    Task PostAsync(Guid run, RecordPosting posting, CancellationToken cancellationToken);
    Task FinalizeAsync(Guid run, CancellationToken cancellationToken);
    Task FailAsync(Guid run, string diagnostic, CancellationToken cancellationToken);
    Task<CapturedHistory> ReadHistoryAsync(Guid run, CancellationToken cancellationToken);
    Task SaveReconciliationAsync(Guid id, Guid run, ReconciliationResult result,
        string? openingPayload, string? closingPayload, CancellationToken cancellationToken);
}

public sealed class CaptureRunException(Guid run, Exception cause)
    : Exception($"Capture run {run} did not complete.", cause)
{
    public Guid Run { get; } = run;
}

public sealed class DurableCapture(IDurableCaptureStore store, ICapturePageSource pages)
{
    public async Task<Guid> CaptureAsync(
        ReconciliationScope scope, IndependentManifest? manifest = null, CancellationToken cancellationToken = default,
        Action<Guid>? runStarted = null)
    {
        var run = await store.StartAsync(scope, manifest, cancellationToken);
        try
        {
            runStarted?.Invoke(run);
            var number = 0;
            var network = scope.AccountAsset.Account.Network;
            await foreach (var page in pages.ReadPagesAsync(scope, cancellationToken).WithCancellation(cancellationToken))
            {
                if (page.RecordIds.Any(id => id.Network != network))
                    throw new InvalidOperationException("Page record identities must belong to the capture network.");
                await store.AppendPageAsync(run, ++number, page, cancellationToken);
                foreach (var posting in page.Postings)
                    await store.PostAsync(run, posting, cancellationToken);
            }

            await store.FinalizeAsync(run, cancellationToken);
            return run;
        }
        catch (Exception cause)
        {
            try
            {
                await store.FailAsync(run, cause.GetType().Name + ": " + cause.Message, CancellationToken.None);
            }
            catch (Exception saveFailure)
            {
                throw new CaptureRunException(run, new AggregateException(cause, saveFailure));
            }

            throw new CaptureRunException(run, cause);
        }
    }
}

public sealed class DurableReconciliation(IDurableCaptureStore store, IBalanceObservationSource balances)
{
    public async Task<(Guid Id, ReconciliationResult Result)> ReconcileAsync(Guid run, CancellationToken cancellationToken = default,
        Action<Guid>? saving = null)
    {
        var history = await store.ReadHistoryAsync(run, cancellationToken);
        var scope = history.Scope;
        var opening = await balances.ReadEvidenceAsync(scope.AccountAsset, scope.Interval.OpeningBoundary, cancellationToken);
        var closing = await balances.ReadEvidenceAsync(scope.AccountAsset, scope.Interval.Last, cancellationToken);
        var result = Reconciliation.Calculate(history, opening.Observation, closing.Observation);
        var id = Guid.NewGuid();
        saving?.Invoke(id);
        await store.SaveReconciliationAsync(id, run, result, opening.RawPayload, closing.RawPayload, cancellationToken);
        return (id, result);
    }
}
