using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class TransactionTests
{
    internal static readonly SourceNetworkId Network = new("xrpl", "fixture");
    internal const string Sender = "fixture-sender";
    internal const string Receiver = "fixture-receiver";
    internal const string Issuer = "fixture-issuer";
    internal const string Currency = "524C555344000000000000000000000000000000";
    internal static readonly AssetId Native = AssetId.Native(Network, "XRP");
    internal static readonly AssetId Token = AssetId.Issued(Network, Currency, Issuer);

    [Fact]
    public void XrpPaymentMatchesBothRawAccountRootDeltas()
    {
        var row = Fixture("xrp-payment");
        var mapped = XrplTransactionMapper.Map(Network, row);
        Assert.Equal(-10_000_000, Amount(mapped, Sender, Native, "balance").ToScaledInteger(6));
        Assert.Equal(-10, Amount(mapped, Sender, Native, "network-fee").ToScaledInteger(6));
        Assert.Equal(10_000_000, Amount(mapped, Receiver, Native, "balance").ToScaledInteger(6));
        Assert.Equal(-10_000_010, DropsDelta(row, Sender));
        Assert.Equal(10_000_000, DropsDelta(row, Receiver));
        Assert.Equal(DeliveryCheck.Match, mapped.Delivery);
        Assert.Equal(row.GetRawText(), mapped.RawJson);
        Assert.Equal(row.GetProperty("hash").GetString(), mapped.Record.Id.Value);
    }

    [Fact]
    public void IssuedPaymentPreservesIssuerAndBothTrustLineSigns()
    {
        var row = Fixture("rlusd-payment");
        var mapped = XrplTransactionMapper.Map(Network, row);
        Assert.Equal(ExactQuantity.Parse("-5"), Amount(mapped, Sender, Token, "balance"));
        Assert.Equal(ExactQuantity.Parse("5"), Amount(mapped, Receiver, Token, "balance"));
        Assert.Equal(-10, Amount(mapped, Sender, Native, "network-fee").ToScaledInteger(6));
        Assert.Equal(IssuedDelta(row, 0), Amount(mapped, Sender, Token, "balance"));
        Assert.Equal(IssuedDelta(row, 1), Amount(mapped, Receiver, Token, "balance"));
        Assert.Equal(-10, DropsDelta(row, Sender));
        Assert.DoesNotContain(mapped.Movements, m => m.Id.AccountAsset.Account.Value == Issuer);
    }

    [Fact]
    public void ConversionAndTrustSetKeepNativeFeesSeparate()
    {
        var row = Fixture("xrp-to-rlusd-conversion");
        var conversion = XrplTransactionMapper.Map(Network, row);
        Assert.Equal(ExactQuantity.Parse("10"), Amount(conversion, Sender, Token, "balance"));
        Assert.Equal(IssuedDelta(row, 1), Amount(conversion, Sender, Token, "balance"));
        Assert.Equal(-35_716_515, Amount(conversion, Sender, Native, "balance").ToScaledInteger(6));
        Assert.Equal(-10, Amount(conversion, Sender, Native, "network-fee").ToScaledInteger(6));
        Assert.Equal(-35_716_525, DropsDelta(row, Sender));
        var trustSetRow = Fixture("trustset");
        var trustSet = XrplTransactionMapper.Map(Network, trustSetRow);
        var fee = Assert.Single(trustSet.Movements);
        Assert.Equal("network-fee", fee.Id.Component);
        Assert.Equal(-10, fee.Quantity.ToScaledInteger(6));
        Assert.Equal(-10, DropsDelta(trustSetRow, Receiver));
    }

    [Theory]
    [InlineData("1", "1", DeliveryCheck.Match)]
    [InlineData("4", "5", DeliveryCheck.Mismatch)]
    [InlineData("1", "unavailable", DeliveryCheck.Unknown)]
    public void PartialPaymentAlwaysUsesTheMetadataQuantity(string credit, string delivered, DeliveryCheck status)
    {
        var row = Payment(101);
        row["tx_json"]!["Flags"] = 131072;
        row["tx_json"]!["DeliverMax"] = TokenAmount("10");
        row["meta"]!["delivered_amount"] = delivered == "unavailable" ? JsonValue.Create(delivered) : TokenAmount(delivered);
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Sender, "100", "88"), Line(Receiver, Issuer, "0", credit));
        var mapped = XrplTransactionMapper.Map(Network, Element(row));
        Assert.Equal(status, mapped.Delivery);
        Assert.Equal(ExactQuantity.Parse(credit), Amount(mapped, Receiver, Token, "balance"));
    }

    [Theory]
    [InlineData("88", 0)]
    [InlineData("85", -3)]
    public void ValidatedFailureKeepsFeeAndAnyResidual(string after, int residual)
    {
        var row = Payment(101);
        row["meta"]!["TransactionResult"] = "tecPATH_DRY";
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Sender, "100", after));
        var mapped = XrplTransactionMapper.Map(Network, Element(row));
        Assert.Equal(DeliveryCheck.NotApplicable, mapped.Delivery);
        Assert.Equal(-12, Amount(mapped, Sender, Native, "network-fee").ToScaledInteger(6));
        if (residual == 0)
            Assert.Single(mapped.Movements);
        else
            Assert.Equal(residual, Amount(mapped, Sender, Native, "balance").ToScaledInteger(6));
    }

    [Fact]
    public void IssuerIdentitySurvivesASignCrossingAndTinyExponent()
    {
        var row = Payment(101);
        row["meta"]!["TransactionResult"] = "tecPATH_DRY";
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Sender, "100", "88"),
            Line(Sender, Issuer, "-1.25", "1e-30"));
        var mapped = XrplTransactionMapper.Map(Network, Element(row));
        var senderIssued = AssetId.Issued(Network, Currency, Sender);
        Assert.Equal(ExactQuantity.Parse("1e-30"), Amount(mapped, Sender, Token, "balance"));
        Assert.Equal(ExactQuantity.Parse("1.25"), Amount(mapped, Sender, senderIssued, "balance"));
        Assert.Equal(ExactQuantity.Parse("-1e-30"), Amount(mapped, Issuer, Token, "balance"));
        Assert.Equal(ExactQuantity.Parse("-1.25"), Amount(mapped, Issuer, senderIssued, "balance"));
        Assert.Equal(ExactQuantity.Parse("0.000001"), ExactQuantity.FromScaledInteger(1, 6));
    }

    [Fact]
    public void MetadataWithUnsupportedBalancePrecisionIsRejected()
    {
        var row = Payment(101);
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Sender, "100", "88"), Line(Sender, Issuer, "0", "1e-129"));
        Assert.Throws<OverflowException>(() => XrplTransactionMapper.Map(Network, Element(row)));
    }

    [Theory]
    [InlineData("AMM", "LPTokenBalance", """{"currency":"LPX","issuer":"fixture-amm","value":"1.25"}""")]
    [InlineData("Escrow", "Amount", "\"12\"")]
    [InlineData("PayChannel", "Balance", "\"12\"")]
    [InlineData("MPToken", "MPTAmount", "\"12\"")]
    public void UnsupportedMonetaryEntryRejectsTheTransaction(string type, string field, string value)
    {
        var row = Payment(101);
        row["meta"]!["AffectedNodes"]!.AsArray().Add(new JsonObject
        {
            ["ModifiedNode"] = new JsonObject
            {
                ["LedgerEntryType"] = type, ["FinalFields"] = new JsonObject { [field] = JsonNode.Parse(value) }
            }
        });
        var error = Assert.Throws<NotSupportedException>(() => XrplTransactionMapper.Map(Network, Element(row)));
        Assert.Contains($"ledger entry '{type}'", error.Message);
        Assert.Contains(row["hash"]!.GetValue<string>(), error.Message);
    }

    [Theory]
    [InlineData("DirectoryNode", """{"Indexes":["fixture-index"]}""")]
    [InlineData("Offer", """{"TakerGets":"500","TakerPays":{"currency":"USD","issuer":"fixture-issuer","value":"3"}}""")]
    public void BookkeepingEntryLeavesMappedBalanceMovementsUnchanged(string type, string fields)
    {
        var row = Payment(101);
        var expected = XrplTransactionMapper.Map(Network, Element(row));
        row["meta"]!["AffectedNodes"]!.AsArray().Add(new JsonObject
        {
            ["CreatedNode"] = new JsonObject { ["LedgerEntryType"] = type, ["NewFields"] = JsonNode.Parse(fields) }
        });

        var mapped = XrplTransactionMapper.Map(Network, Element(row));
        Assert.Equal(expected.Movements.ToArray(), mapped.Movements.ToArray());
        Assert.Equal(DeliveryCheck.Match, mapped.Delivery);
    }

    [Fact]
    public void MissingFeeMetadataIsRejected()
    {
        var row = Payment(101);
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Receiver, "0", "1"));
        Assert.Throws<FormatException>(() => XrplTransactionMapper.Map(Network, Element(row)));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("18446744073709551616")]
    public void DropsWithFractionOrOverflowAreRejected(string malformed)
    {
        var row = Payment(101);
        row["meta"]!["AffectedNodes"] = new JsonArray(Root(Sender, "100", malformed));
        Assert.Throws<FormatException>(() => XrplTransactionMapper.Map(Network, Element(row)));
    }

    internal static JsonElement Fixture(string name) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json")));

    internal static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);

    internal static JsonObject Payment(int ledger, string hash = "tx-1") => new()
    {
        ["hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash))),
        ["ledger_index"] = ledger, ["validated"] = true,
        ["tx_json"] = new JsonObject
        {
            ["Account"] = Sender, ["Destination"] = Receiver, ["TransactionType"] = "Payment",
            ["Fee"] = "12", ["DeliverMax"] = "1"
        },
        ["meta"] = new JsonObject
        {
            ["TransactionResult"] = "tesSUCCESS", ["TransactionIndex"] = 0, ["delivered_amount"] = "1",
            ["AffectedNodes"] = new JsonArray(Root(Sender, "100", "87"), Root(Receiver, "0", "1"))
        }
    };

    private static JsonObject Root(string account, string before, string after) => new()
    {
        ["ModifiedNode"] = new JsonObject
        {
            ["LedgerEntryType"] = "AccountRoot",
            ["PreviousFields"] = new JsonObject { ["Balance"] = before },
            ["FinalFields"] = new JsonObject { ["Account"] = account, ["Balance"] = after }
        }
    };

    private static JsonObject Line(string low, string high, string before, string after) => new()
    {
        ["ModifiedNode"] = new JsonObject
        {
            ["LedgerEntryType"] = "RippleState",
            ["PreviousFields"] = new JsonObject { ["Balance"] = new JsonObject { ["currency"] = Currency, ["value"] = before } },
            ["FinalFields"] = new JsonObject
            {
                ["Balance"] = new JsonObject { ["currency"] = Currency, ["value"] = after },
                ["LowLimit"] = new JsonObject { ["currency"] = Currency, ["issuer"] = low },
                ["HighLimit"] = new JsonObject { ["currency"] = Currency, ["issuer"] = high }
            }
        }
    };

    private static JsonObject TokenAmount(string value) => new()
    {
        ["currency"] = Currency, ["issuer"] = Issuer, ["value"] = value
    };

    private static ExactQuantity Amount(XrplTransaction transaction, string account, AssetId asset, string component) =>
        Assert.Single(transaction.Movements, m => m.Id.AccountAsset == new AccountAsset(new(Network, account), asset)
            && m.Id.Component == component).Quantity;

    private static long DropsDelta(JsonElement row, string account)
    {
        var node = row.GetProperty("meta").GetProperty("AffectedNodes").EnumerateArray()
            .Where(wrapper => wrapper.TryGetProperty("ModifiedNode", out _))
            .Select(wrapper => wrapper.GetProperty("ModifiedNode"))
            .Single(node => node.GetProperty("LedgerEntryType").GetString() == "AccountRoot"
                && node.TryGetProperty("FinalFields", out var fields) && fields.GetProperty("Account").GetString() == account);
        return long.Parse(node.GetProperty("FinalFields").GetProperty("Balance").GetString()!) -
            long.Parse(node.GetProperty("PreviousFields").GetProperty("Balance").GetString()!);
    }

    private static ExactQuantity IssuedDelta(JsonElement row, int lowSideNode)
    {
        var node = row.GetProperty("meta").GetProperty("AffectedNodes")[lowSideNode].GetProperty("ModifiedNode");
        static ExactQuantity Value(JsonElement fields) =>
            ExactQuantity.Parse(fields.GetProperty("Balance").GetProperty("value").GetString()!);
        return Value(node.GetProperty("FinalFields")) - Value(node.GetProperty("PreviousFields"));
    }
}
