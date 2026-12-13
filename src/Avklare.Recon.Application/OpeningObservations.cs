namespace Avklare.Recon.Application;

// Observations never revise customer declarations, establish coverage or authorize issuance.
public sealed record OpeningJob(Guid JobId, Guid WalletId, long OriginalVersion, DateTime OpeningDate,
    string Address, string Generation, Guid SessionId, string State, long Fence, string? Result,
    DateTime CreatedUtc, DateTime? DeadlineUtc);
public sealed record OpeningSelection(Guid OperationId, Guid JobId, Guid WalletId, long OriginalVersion, DateTime AcceptedUtc);
public interface IOpeningObservations
{
    Task<OpeningJob> ReserveAsync(PortfolioActor actor, Guid operationId, Guid walletId, long version, CancellationToken token = default);
    Task<IReadOnlyList<OpeningJob>> ReadAsync(PortfolioActor actor, Guid walletId, CancellationToken token = default);
    Task<IReadOnlyList<OpeningSelection>> SelectionsAsync(PortfolioActor actor, Guid walletId, CancellationToken token = default);
    Task AcceptAsync(PortfolioActor actor, Guid operationId, Guid jobId, CancellationToken token = default);
}
public sealed record OpeningAsset(string Currency, string? Issuer, string Quantity, string Unit, string Interpretation);
public sealed record OpeningResult(string Outcome, bool Complete, string Generation, Guid SessionId,
    string Endpoint, string ReaderVersion, string PolicyVersion, string Trust,
    string Lifecycle, uint? Predecessor, string? PredecessorHash, uint? FirstIncluded, string? FirstIncludedHash,
    IReadOnlyList<OpeningAsset> Assets, string TrustLineOutcome = "NotAssessed", string Scope = "AllSupportedAccountAssets",
    string StateAuthentication = "NotAuthenticated", string HistoryCompleteness = "NotAssessed");
public sealed record OpeningExchange(long Attempt, string Probe, byte[] Request);
public interface IOpeningWork
{
    Task<OpeningJob?> ClaimAsync(Guid worker, CancellationToken token = default);
    Task<long> DispatchAsync(Guid worker, OpeningJob job, string probe, byte[] request, CancellationToken token);
    Task RecordAsync(Guid worker, OpeningJob job, long attempt, byte[]? response, string? failure, CancellationToken token);
    Task PublishAsync(Guid worker, OpeningJob job, OpeningResult result, CancellationToken token);
}
public interface IOpeningReader
{
    Task<OpeningResult> ReadAsync(OpeningJob job, Func<string, byte[], CancellationToken, Task<byte[]>> exchange, CancellationToken token);
}
// There is deliberately no HTTP transport in this mission. Implementations must supply offline bytes.
public interface IOfflineOpeningTransport
{
    string Endpoint { get; }
    Task<byte[]> SendAsync(byte[] request, CancellationToken token);
}
public sealed class OpeningWorker(IOpeningWork work, IOpeningReader reader, IOfflineOpeningTransport transport)
{
    public async Task<bool> RunOnceAsync(Guid worker, CancellationToken token = default)
    {
        var job = await work.ClaimAsync(worker, token);
        if (job is null) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(0, Math.Min(120, (job.DeadlineUtc!.Value - DateTime.UtcNow).TotalSeconds))));
        OpeningResult result;
        try
        {
            result = await reader.ReadAsync(job, async (probe, request, ct) =>
            {
                for (var retry = 0; ; retry++)
                {
                    var attempt = await work.DispatchAsync(worker, job, probe, request, ct);
                    byte[] response;
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(8));
                        response = await transport.SendAsync(request, timeout.Token).WaitAsync(timeout.Token);
                        if (response.Length is < 1 or > 2 * 1024 * 1024) throw new InvalidDataException("Response limit.");
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
                    {
                        await work.RecordAsync(worker, job, attempt, null, ex is OperationCanceledException ? "CancelledOrTimeout" : "TransportFailure", CancellationToken.None);
                        if (retry == 1 || ex is InvalidDataException || ct.IsCancellationRequested) throw;
                        continue;
                    }
                    await work.RecordAsync(worker, job, attempt, response, null, CancellationToken.None);
                    return response;
                }
            }, deadline.Token);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or OperationCanceledException or IOException or ArgumentException or System.Text.Json.JsonException)
        {
            result = new(ex is OperationCanceledException ? "CancelledOrTimeout" : "Unavailable", false, job.Generation, job.SessionId,
                transport.Endpoint, "opening-reader-2", "opening-policy-2", "EndpointAttested", "Unknown", null, null, null, null, []);
        }
        await work.PublishAsync(worker, job, result, CancellationToken.None);
        return true;
    }
}
