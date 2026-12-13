using System.Globalization;
using System.Security.Cryptography;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Portfolio;

internal sealed class ManagedWalletWorker(ManagedWalletDatabase database, IManagedWalletGenerator? generator,
    IManagedKeyProtector? protector, ManagedWalletSettings settings,
    IManagedFundingTransport? funding, IManagedFundingObserver? observer, ILogger<ManagedWalletWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var schedule = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try
            {
                if (await database.ClaimAsync(settings.FundingEpoch, stoppingToken, settings.Live) is { } job)
                    await RunAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Managed wallet worker deferred recovery ({FailureType}).", ex.GetType().Name);
            }
        } while (await schedule.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunAsync(ManagedJob job, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var work = deadline.Token;
        if (job.Kind == "Create")
        {
            if (generator is null || protector is null) throw new InvalidOperationException("Managed wallet creation is unavailable.");
            var (address, seed) = await generator.GenerateAsync(work);
            try
            {
                var envelope = protector.Seal(new(job.OwnerId, job.WalletId, address), seed);
                await database.WorkAsync(job, "Commit", new { Address = address, Envelope = envelope }, work);
            }
            finally { CryptographicOperations.ZeroMemory(seed); }
            return;
        }

        if (job.Kind == "Fund" && settings.FundingEpoch is { } epoch && funding is not null)
        {
            FundingAnchor anchor;
            try
            {
                anchor = await funding.PinAsync(settings.Generation!, job.Address!, job.AmountDrops!, work);
                await database.WorkAsync(job, "Permit", new
                {
                    Epoch = epoch, anchor.Generation, AnchorIndex = anchor.Index, AnchorHash = anchor.Hash,
                    NetworkEvidence = anchor.Evidence
                }, work, settings.Live);
            }
            catch (Exception e) when (e is InvalidDataException || e is SqlException { Number: >= 51800 and <= 52099 })
            {
                await database.WorkAsync(job, "Refuse", null, work, settings.Live);
                return;
            }

            // A cancelled or lost SQL acknowledgement never permits dispatch. Recovery observes only.
            work.ThrowIfCancellationRequested();
            var receipt = await funding.FundAsync(job.Address!, job.AmountDrops!, work);
            await database.WorkAsync(job, "Receipt", new { receipt.Outcome, receipt.TransactionHash, NetworkEvidence = receipt.Evidence }, work, settings.Live);
            return;
        }

        if (job.Kind == "Observe" && observer is not null)
        {
            var anchor = new FundingAnchor(job.Generation!, job.AnchorIndex!.Value, job.AnchorHash!);
            var found = await observer.ObserveAsync(job.Address!, anchor, job.AcknowledgedHash, work);
            await database.WorkAsync(job, "Observe", new
            {
                job.Generation, found.Outcome, found.TransactionHash, found.LedgerHash, found.LedgerIndex, NetworkEvidence = found.Evidence,
                Address = found.Destination, found.Sender,
                DeliveredDrops = ParseDrops(found.DeliveredDrops), FeeDrops = ParseDrops(found.FeeDrops)
            }, work, settings.Live);
        }
    }

    private static long? ParseDrops(string? value) => value is null ? null : long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
}
