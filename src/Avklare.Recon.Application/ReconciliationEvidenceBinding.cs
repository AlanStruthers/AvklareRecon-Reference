using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

public sealed record BindingHeader(long Ledger, string Hash, string ParentHash, string TransactionRoot);
public sealed record BindingRecord(string Id, long Ledger, string LedgerHash, uint TransactionIndex,
    string TransactionSha256, string MetadataSha256);
public sealed record BindingMovement(string RecordId, string Component, string Quantity);
public sealed record BindingBalanceSource(string Endpoint, string Operator, string Backend, string Session,
    string LedgerHash, string Quantity, string Status, object Transcript);
public sealed record BindingBalance(long Ledger, string Hash, string Quantity, string EvidenceId, BindingBalanceSource[] Sources);
public sealed record BindingAsset(Guid ReconciliationId, string Currency, string? Issuer,
    BindingBalance Opening, BindingBalance Closing, BindingMovement[] Movements);
public sealed record ReconciliationBindingProof(string Network, string Account, long First, long Last,
    BindingHeader[] Headers, BindingRecord[] Records, BindingAsset[] Assets);

public static class ReconciliationEvidenceBinding
{
    public static void VerifyAsset(CapturedHistory capture, BindingAsset asset, IReadOnlyList<BindingRecord> records,
        IReadOnlyList<BindingHeader> headers)
    {
        var scope = capture.Scope;
        if (scope.AccountAsset.Asset.Currency != asset.Currency || scope.AccountAsset.Asset.Issuer != asset.Issuer ||
            scope.Interval.OpeningBoundary != asset.Opening.Ledger || scope.Interval.Last != asset.Closing.Ledger ||
            headers[0].Hash != asset.Opening.Hash || headers[^1].Hash != asset.Closing.Hash)
            throw new InvalidDataException("Financial binding scope or balance anchor differs from capture.");
        var expected = records.Select(record => (record.Id, record.Ledger)).ToHashSet();
        if (expected.Count != records.Count ||
            !expected.SetEquals(capture.Records.Select(record => (record.Id.Value, record.Sequence))))
            throw new InvalidDataException("Authenticated transaction membership differs from sealed capture.");
        var movements = asset.Movements.Select(row => (row.RecordId, row.Component, row.Quantity)).ToHashSet();
        if (movements.Count != asset.Movements.Length || !movements.SetEquals(capture.Movements
            .Select(row => (row.Id.Evidence.Value, row.Id.Component, row.Quantity.ToString()))))
            throw new InvalidDataException("Authenticated financial movements differ from sealed capture.");
        var calculated = capture.Movements.Aggregate(ExactQuantity.Parse(asset.Opening.Quantity),
            (quantity, movement) => quantity + movement.Quantity);
        if (calculated != ExactQuantity.Parse(asset.Closing.Quantity))
            throw new InvalidDataException("Bound historical balances do not agree with exact financial movements.");
    }
}
