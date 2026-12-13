using System.Text.Json;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplDecodedFinancialRecord(JsonElement Transaction, JsonElement Metadata);

public static class XrplAuthenticatedMapper
{
    public static XrplTransaction Map(SourceNetworkId network, XrplAuthenticatedTransaction authenticated,
        XrplDecodedFinancialRecord decoded)
    {
        var transaction = decoded.Transaction;
        var metadata = decoded.Metadata;
        // The shared fee mapper assumes the Account pays. New fee attribution and
        // transaction families need explicit monetary review before use here.
        if (transaction.Text("TransactionType") is not ("Payment" or "TrustSet") ||
            transaction.TryGetProperty("Sponsor", out _) || transaction.TryGetProperty("Delegate", out _) ||
            transaction.TryGetProperty("FeePayer", out _))
            throw new NotSupportedException("This authenticated XRPL transaction has unreviewed financial semantics.");

        var meta = metadata.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        if (meta.TryGetValue("DeliveredAmount", out var delivered))
            meta.Add("delivered_amount", delivered);
        var row = JsonSerializer.SerializeToElement(new
        {
            validated = true,
            ledger_index = authenticated.Record.Ledger,
            ledger_hash = authenticated.LedgerHash,
            hash = authenticated.Record.Id,
            tx_json = transaction,
            meta
        });
        var result = XrplTransactionMapper.Map(network, row);
        if (result.Delivery == DeliveryCheck.Mismatch)
            throw new InvalidDataException("Authenticated delivered amount conflicts with movement metadata.");
        return result;
    }
}
