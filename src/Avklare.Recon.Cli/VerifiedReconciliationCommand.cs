using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;

namespace Avklare.Recon.Cli;

internal static class VerifiedReconciliationCommand
{
    private const string DecoderHash = "E8F2BFF5E1C5F45A4EEFC272CF6C087255EBC69C2F04BB382FB05617DD6914DA";
    private sealed record Decoded(string Version, XrplDecodedFinancialRecord[] Records);

    public static async Task<int> AssessRetainedAsync(CaptureDatabase database, Guid operation, Guid publication,
        CancellationToken token, Guid[]? reconciliations = null, Guid? parent = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(XrplTestnetSession.RunTimeout);
        var authenticated = new List<(string Session, string Account, XrplAuthenticatedTransaction[] Records)>();
        var chains = new List<BindingHeader[]>();
        var unresolved = new List<string>();
        var envelope = await VerificationEvidenceCommand.ReplayRecordedAsync(new SqlVerificationStore(database),
            publication, deadline.Token, (source, experiment) =>
            {
                var relevant = experiment.Relevant.ToHashSet();
                chains.Add(experiment.Pinned.Select(h => new BindingHeader(h.Ledger,h.Hash,h.ParentHash,h.TransactionRoot)).ToArray());
                unresolved.AddRange(experiment.Unresolved.Select(row => row.Record.Id+": "+row.Reason));
                authenticated.Add((source.Session, source.Account, experiment.AuthenticatedTransactions
                    .Where(transaction => relevant.Contains(transaction.Record)).ToArray()));
            });
        var script = Path.GetFullPath("tools/xrpl-codec/financial.cjs");
        var text = new UTF8Encoding(false, true).GetString(await File.ReadAllBytesAsync(script, deadline.Token))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))) != DecoderHash)
            throw new InvalidDataException("Financial decoder fingerprint does not match the pinned model.");

        var summaries = new List<object>();
        var bindingRecords = new List<BindingRecord>();
        var bindingMovements = new List<DiagnosticFinancialMovement>();
        foreach (var evidence in authenticated)
        {
            var unsupported = new List<string>();
            var verified = new List<object>();
            try
            {
                var decoded = await LedgerExperimentCommand.RunCodecAsync<Decoded>(script,
                    new { records = evidence.Records.Select(row => new { transaction = row.Transaction, metadata = row.Metadata }) },
                    deadline.Token);
                if (decoded.Version != "2.11.0" || decoded.Records.Length != evidence.Records.Length)
                    throw new InvalidDataException("Financial decoder returned incomplete or incompatible evidence.");
                for (var i = 0; i < evidence.Records.Length; i++)
                {
                    var record = evidence.Records[i];
                    try
                    {
                        if (reconciliations is { Length: > 0 })
                        {
                            if (!decoded.Records[i].Metadata.TryGetProperty("TransactionIndex",out var index) ||
                                !index.TryGetUInt32(out var transactionIndex))
                                throw new InvalidDataException("Authenticated metadata lacks a valid transaction index.");
                            bindingRecords.Add(new(record.Record.Id,record.Record.Ledger,record.LedgerHash,transactionIndex,
                                HashBlob(record.Transaction),HashBlob(record.Metadata)));
                        }
                        var result = XrplAuthenticatedMapper.Map(new SourceNetworkId("xrpl", evidence.Session), record, decoded.Records[i]);
                        bindingMovements.AddRange(result.Movements.Where(m => m.Id.AccountAsset.Account.Value == evidence.Account)
                            .Select(m => new DiagnosticFinancialMovement(m.Id.Evidence.Value,m.Id.AccountAsset.Asset.Currency,
                                m.Id.AccountAsset.Asset.Issuer,m.Id.Component,m.Quantity.ToString())));
                        verified.Add(new
                        {
                            id = record.Record.Id, ledger = record.Record.Ledger, record.LedgerHash, result.TransactionIndex,
                            transactionSha256 = HashBlob(record.Transaction), metadataSha256 = HashBlob(record.Metadata),
                            movements = result.Movements.Where(movement => movement.Id.AccountAsset.Account.Value == evidence.Account)
                                .Select(movement => new { movement.Id.Component, currency = movement.Id.AccountAsset.Asset.Currency,
                                    issuer = movement.Id.AccountAsset.Asset.Issuer, quantity = movement.Quantity.ToString() }).ToArray()
                        });
                    }
                    catch (Exception ex) when (ex is FormatException or NotSupportedException or InvalidDataException)
                    {
                        unsupported.Add(record.Record.Id + ": " + ex.Message);
                    }
                }
            }
            catch (InvalidDataException)
            {
                unsupported.Add("Canonical binary financial decoding is unavailable for part of the retained record set.");
            }
            summaries.Add(new { evidence.Session, evidence.Account, verified, unsupported });
            unresolved.AddRange(unsupported);
        }
        var store = new SqlReconciliationBindingStore(database);
        PublishedReconciliationBinding resultRecord;
        if (reconciliations is { Length: > 0 })
        {
            if (authenticated.Count != 1 || chains.Count != 1 ||
                envelope.GetProperty("outcome").GetString() != "completed" || envelope.GetProperty("trust").GetString() != "attested")
                throw new InvalidDataException("Capture diagnostics require one completed retained endpoint trace. Other evidence remains available as unbound diagnostics.");
            var inputs = new List<DiagnosticCaptureInput>();
            foreach (var id in reconciliations) inputs.Add(await store.ReadCaptureAsync(id,deadline.Token));
            var diagnostic = await XrplCaptureDiagnostic.AssessAsync(inputs.ToArray(),chains[0],
                bindingRecords.OrderBy(r => r.Ledger).ThenBy(r => r.TransactionIndex).ThenBy(r => r.Id,StringComparer.Ordinal).ToArray(),
                bindingMovements.OrderBy(m => m.Currency,StringComparer.Ordinal).ThenBy(m => m.Issuer,StringComparer.Ordinal)
                    .ThenBy(m => m.RecordId,StringComparer.Ordinal).ThenBy(m => m.Component,StringComparer.Ordinal).ToArray(),
                authenticated[0].Account,unresolved.ToArray(),envelope.GetProperty("coverage").GetString()!,
                envelope.GetProperty("trust").GetString()!,DecoderHash,LedgerReplayCommand.ReviewedModel,
                LedgerReplayCommand.OriginalLock,deadline.Token);
            resultRecord = await store.PublishCaptureDiagnosticAsync(operation,publication,diagnostic,deadline.Token,parent);
            Console.WriteLine($"financial-binding={diagnostic.FinancialBinding} history={diagnostic.HistoryCompleteness} trust={diagnostic.SourceTrust} " +
                $"balance={string.Join(',',diagnostic.Assets.Select(a => a.Balance))} " +
                $"balance-evidence={string.Join(',',diagnostic.Assets.Select(a => a.BalanceEvidence))} balance-corroboration={diagnostic.BalanceCorroboration}");
        }
        else resultRecord = await store.PublishDiagnosticAsync(operation,
            publication, new
            {
                decoderSha256 = DecoderHash, trust = envelope.GetProperty("trust"),
                coverage = envelope.GetProperty("coverage"), balance = "NotAssessed",
                binding = "NoSealedFinancialCaptureOrCorroboratedBalances",
                replay = summaries
            }, deadline.Token);
        Console.WriteLine($"assessment={operation:D} verification={publication:D} eligible={resultRecord.Eligible} " +
            $"reason={resultRecord.Reason}");
        return 6;
    }

    private static string HashBlob(string hex) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(hex)));
}
