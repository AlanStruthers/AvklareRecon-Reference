using System.Collections.Immutable;
using System.Text.Json;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public enum DeliveryCheck
{
    NotApplicable,
    Unknown,
    Match,
    Mismatch
}

public sealed record XrplTransaction(
    SourceRecord Record,
    uint TransactionIndex,
    string Result,
    ImmutableArray<Movement> Movements,
    DeliveryCheck Delivery,
    string RawJson);

public static class XrplTransactionMapper
{
    private const uint PartialPaymentFlag = 0x0002_0000;

    public static XrplTransaction Map(SourceNetworkId network, JsonElement row)
    {
        var ledger = row.ValidatedLedger();
        var transaction = row.Require("tx_json", JsonValueKind.Object);
        var hash = row.Hash("hash");
        if ((transaction.TryGetProperty("hash", out _) && transaction.Hash("hash") != hash) ||
            (transaction.TryGetProperty("ledger_index", out _) && transaction.Number("ledger_index") != ledger))
            throw new FormatException("Conflicting XRPL transaction identity fields.");

        var record = new SourceRecord(new EvidenceId(network, hash), ledger);
        var meta = row.Require("meta", JsonValueKind.Object);
        var result = meta.Text("TransactionResult");
        if (result != "tesSUCCESS" && !result.StartsWith("tec", StringComparison.Ordinal))
            throw new NotSupportedException($"Unsupported validated XRPL transaction result '{result}'.");

        var native = AssetId.Native(network, "XRP");
        var sender = new AccountAsset(new AccountId(network, transaction.Text("Account")), native);
        var fee = XrplJson.Drops(transaction.Text("Fee"));
        var deltas = ReadDeltas(network, native, meta, hash);
        if (fee != default && !deltas.ContainsKey(sender))
            throw new FormatException("The transaction fee has no sender AccountRoot balance change in metadata.");

        var movements = ImmutableArray.CreateBuilder<Movement>();
        foreach (var (accountAsset, delta) in deltas)
        {
            var chargedFee = accountAsset == sender ? fee : default;
            if (chargedFee != default)
                movements.Add(new(new(record.Id, accountAsset, "network-fee"), default(ExactQuantity) - chargedFee));

            var residual = delta + chargedFee;
            if (residual != default)
                movements.Add(new(new(record.Id, accountAsset, "balance"), residual));
        }

        return new(record, meta.Number("TransactionIndex"), result, movements.ToImmutable(),
            CheckDelivery(network, native, row, result, deltas), row.GetRawText());
    }

    private static Dictionary<AccountAsset, ExactQuantity> ReadDeltas(SourceNetworkId network, AssetId native,
        JsonElement meta, string hash)
    {
        var deltas = new Dictionary<AccountAsset, ExactQuantity>();
        foreach (var wrapper in meta.Require("AffectedNodes", JsonValueKind.Array).EnumerateArray())
        {
            if (wrapper.ValueKind != JsonValueKind.Object)
                throw new FormatException("Expected an XRPL affected node object.");
            var properties = wrapper.EnumerateObject().ToArray();
            if (properties.Length != 1)
                throw new FormatException("Expected one operation per XRPL affected node.");

            var operation = properties[0].Name;
            if (operation is not ("CreatedNode" or "ModifiedNode" or "DeletedNode"))
                throw new NotSupportedException($"Unsupported XRPL affected node operation '{operation}'.");

            var node = properties[0].Value;
            var type = node.Text("LedgerEntryType");
            if (type is "DirectoryNode" or "Offer")
                continue; // Directory entries index objects. Offer amounts describe an order, not held funds.
            if (type is not ("AccountRoot" or "RippleState"))
                throw new NotSupportedException(
                    $"No XRPL movement mapping for affected ledger entry '{type}' in transaction '{hash}'.");

            var created = operation == "CreatedNode";
            var deleted = operation == "DeletedNode";
            JsonElement? previous = node.TryGetProperty("PreviousFields", out _)
                ? node.Require("PreviousFields", JsonValueKind.Object)
                : null;

            if (!created && !deleted && previous?.TryGetProperty("Balance", out _) != true)
                continue; // ModifiedNode omits Balance from PreviousFields when it did not change.

            var fields = node.Require(created ? "NewFields" : "FinalFields", JsonValueKind.Object);
            if (type == "AccountRoot")
            {
                var final = XrplJson.Drops(fields.Text("Balance"));
                var prior = previous.HasValue && previous.Value.TryGetProperty("Balance", out _)
                    ? XrplJson.Drops(previous.Value.Text("Balance")) : final;
                Add(deltas, new AccountId(network, fields.Text("Account")), native,
                    (deleted ? default : final) - (created ? default : prior));
                continue;
            }

            var lowLimit = fields.Require("LowLimit", JsonValueKind.Object);
            var highLimit = fields.Require("HighLimit", JsonValueKind.Object);
            var low = new AccountId(network, lowLimit.Text("issuer"));
            var high = new AccountId(network, highLimit.Text("issuer"));
            var currency = lowLimit.Text("currency");
            if (low == high || currency != highLimit.Text("currency") || currency == "XRP")
                throw new FormatException("Invalid XRPL trust-line identity.");

            var after = TrustLineBalance(fields, currency);
            var before = previous.HasValue && previous.Value.TryGetProperty("Balance", out _)
                ? TrustLineBalance(previous.Value, currency) : after;
            if (!created)
                AddTrustLinePosition(deltas, low, high, currency, before, subtract: true);
            if (!deleted)
                AddTrustLinePosition(deltas, low, high, currency, after, subtract: false);
        }

        return deltas;
    }

    private static ExactQuantity TrustLineBalance(JsonElement fields, string currency)
    {
        var balance = fields.Require("Balance", JsonValueKind.Object);
        if (balance.Text("currency") != currency)
            throw new FormatException("XRPL trust-line balance currency does not match its limits.");

        return ExactQuantity.Parse(balance.Text("value"));
    }

    private static void AddTrustLinePosition(Dictionary<AccountAsset, ExactQuantity> deltas, AccountId low,
        AccountId high, string currency, ExactQuantity lowBalance, bool subtract)
    {
        // A positive low-side balance is issued by high. A negative balance is issued by low.
        // Apply each endpoint position separately because a line can cross zero and change issuer.
        var issuer = lowBalance.IsNegative() ? low : high;
        var asset = AssetId.Issued(issuer.Network, currency, issuer.Value);
        var delta = subtract ? default(ExactQuantity) - lowBalance : lowBalance;
        Add(deltas, low, asset, delta);
        Add(deltas, high, asset, default(ExactQuantity) - delta);
    }

    private static void Add(Dictionary<AccountAsset, ExactQuantity> deltas, AccountId account, AssetId asset, ExactQuantity quantity)
    {
        var key = new AccountAsset(account, asset);
        deltas[key] = deltas.GetValueOrDefault(key) + quantity;
    }

    private static DeliveryCheck CheckDelivery(SourceNetworkId network, AssetId native, JsonElement row, string result,
        Dictionary<AccountAsset, ExactQuantity> deltas)
    {
        var tx = row.GetProperty("tx_json");
        if (tx.Text("TransactionType") != "Payment" || result != "tesSUCCESS")
            return DeliveryCheck.NotApplicable;

        var destination = new AccountId(network, tx.Text("Destination"));
        var meta = row.GetProperty("meta");
        var hasRequested = tx.TryGetProperty("DeliverMax", out var requested) || tx.TryGetProperty("Amount", out requested);
        var request = hasRequested ? ReadAmount(network, native, requested) : default;

        if (!meta.TryGetProperty("delivered_amount", out var delivered) ||
            (delivered.ValueKind == JsonValueKind.String && delivered.GetString() == "unavailable"))
            return DeliveryCheck.Unknown;

        var delivery = ReadAmount(network, native, delivered);
        var partial = tx.TryGetProperty("Flags", out _) && (tx.Number("Flags") & PartialPaymentFlag) != 0;
        if (hasRequested && (delivery.Asset != request.Asset ||
            (partial ? (request.Quantity - delivery.Quantity).IsNegative() : delivery.Quantity != request.Quantity)))
            return DeliveryCheck.Mismatch;

        if (delivery.Asset.IsNative && destination.Value == tx.Text("Account"))
            return DeliveryCheck.Unknown; // Net native movement alone cannot establish gross self-delivery.

        var observed = deltas.GetValueOrDefault(new AccountAsset(destination, delivery.Asset));
        return observed == delivery.Quantity ? DeliveryCheck.Match : DeliveryCheck.Mismatch;
    }

    private static (AssetId Asset, ExactQuantity Quantity) ReadAmount(SourceNetworkId network, AssetId native, JsonElement amount)
    {
        if (amount.ValueKind == JsonValueKind.String)
            return (native, XrplJson.Drops(amount.GetString()!));

        var quantity = ExactQuantity.Parse(amount.Text("value"));
        var currency = amount.Text("currency");
        if (quantity.IsNegative() || currency == "XRP")
            throw new FormatException("Invalid delivered or requested issued amount.");

        return (AssetId.Issued(network, currency, amount.Text("issuer")), quantity);
    }
}
