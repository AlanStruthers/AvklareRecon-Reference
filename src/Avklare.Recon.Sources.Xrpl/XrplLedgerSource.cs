using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplLedgerHeader(uint Index, string Hash, DateTimeOffset CloseTime, uint ResolutionSeconds, string RawJson);

public sealed record XrplCutoff(XrplLedgerHeader LastBeforeEnd, XrplLedgerHeader FirstAtOrAfterEnd);

public sealed record XrplFeeSettings(
    uint Index, ExactQuantity ReserveBase, ExactQuantity ReserveIncrement, ExactQuantity BaseFee, string RawJson)
{
    public ExactQuantity ReserveFor(uint ownerCount) => ReserveBase +
        ExactQuantity.FromScaledInteger(ReserveIncrement.ToScaledInteger(6) * ownerCount, 6);
}

public sealed class XrplLedgerSource(IXrplTransport transport)
{
    private const string FeeSettingsIndex = "4BC50C9B0D8515D3EAAE1E74B29A95804346C491EE1A95BF25E4AAB854A6A651";
    private static readonly DateTimeOffset RippleEpoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly XrplRpc _rpc = new(transport);

    public async Task<XrplLedgerHeader> ReadHeaderAsync(uint? ledger = null, CancellationToken cancellationToken = default)
    {
        if (ledger == 0)
            throw new ArgumentOutOfRangeException(nameof(ledger));

        var response = await _rpc.ReadAsync("ledger", new JsonObject
        {
            ["ledger_index"] = ledger.HasValue ? JsonValue.Create(ledger.Value) : JsonValue.Create("validated")
        }, cancellationToken);
        response.EnsureSuccess("ledger");
        var index = response.Result.ValidatedLedger(ledger);
        var header = response.Result.Require("ledger", JsonValueKind.Object);
        var hash = response.Result.Text("ledger_hash");
        if ((header.TryGetProperty("ledger_index", out _) && header.Number("ledger_index") != index) ||
            (header.TryGetProperty("ledger_hash", out _) && header.Text("ledger_hash") != hash) ||
            (header.TryGetProperty("closed", out var closed) && closed.ValueKind != JsonValueKind.True))
            throw new FormatException("Conflicting XRPL ledger header fields.");

        var resolution = header.Number("close_time_resolution");
        if (resolution == 0)
            throw new FormatException("XRPL ledger close time resolution must be positive.");
        return new(index, hash, RippleEpoch.AddSeconds(header.Number("close_time")), resolution, response.RawJson);
    }

    /// <summary>Finds consecutive validated headers bracketing the period end in the supplied search range.</summary>
    public async Task<XrplCutoff?> FindCutoffAsync(DateTimeOffset periodEnd, uint earliestLedger,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(earliestLedger);
        var upper = await ReadHeaderAsync(cancellationToken: cancellationToken);
        if (upper.CloseTime < periodEnd || earliestLedger >= upper.Index)
            return null;

        var lower = await ReadHeaderAsync(earliestLedger, cancellationToken);
        if (lower.CloseTime > upper.CloseTime)
            throw new FormatException("XRPL ledger close times are out of order.");
        if (lower.CloseTime >= periodEnd)
            return null;

        while (upper.Index - lower.Index > 1)
        {
            var middle = await ReadHeaderAsync(lower.Index + (upper.Index - lower.Index) / 2, cancellationToken);
            if (middle.CloseTime < lower.CloseTime || middle.CloseTime > upper.CloseTime)
                throw new FormatException("XRPL ledger close times are out of order.");

            if (middle.CloseTime < periodEnd)
                lower = middle;
            else
                upper = middle;
        }
        return new(lower, upper);
    }

    public async Task<XrplFeeSettings> ReadFeeSettingsAsync(uint ledger, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(ledger);
        var response = await _rpc.ReadAsync("ledger_entry", new JsonObject
        {
            ["index"] = FeeSettingsIndex, ["ledger_index"] = ledger
        }, cancellationToken);
        response.EnsureSuccess("ledger_entry");
        var result = response.Result;
        var index = result.ValidatedLedger(ledger);
        var node = result.Require("node", JsonValueKind.Object);
        if (node.Text("LedgerEntryType") != "FeeSettings" || result.Text("index") != FeeSettingsIndex)
            throw new FormatException("XRPL ledger_entry returned an unexpected object.");

        if (node.TryGetProperty("ReserveBaseDrops", out _))
            return new(index, XrplJson.Drops(node.Text("ReserveBaseDrops")), XrplJson.Drops(node.Text("ReserveIncrementDrops")),
                XrplJson.Drops(node.Text("BaseFeeDrops")), response.RawJson);

        if (!ulong.TryParse(node.Text("BaseFee"), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var baseFee))
            throw new FormatException("Invalid XRPL legacy BaseFee.");
        return new(index, ExactQuantity.FromScaledInteger(node.Number("ReserveBase"), 6),
            ExactQuantity.FromScaledInteger(node.Number("ReserveIncrement"), 6), ExactQuantity.FromScaledInteger(baseFee, 6),
            response.RawJson);
    }
}
