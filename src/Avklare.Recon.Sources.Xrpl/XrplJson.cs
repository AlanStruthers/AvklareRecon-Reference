using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

/// <summary>Exchanges JSON-RPC messages. The adapter supplies the method and API v2 parameter object.</summary>
public interface IXrplTransport
{
    Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken);
}

public sealed class XrplRpcException(string method, string code) : Exception($"XRPL {method} returned '{code}'.")
{
    public string Code { get; } = code;
}

internal sealed class XrplRpc(IXrplTransport transport)
{
    public async Task<RpcResponse> ReadAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        parameters["api_version"] = 2;
        var response = await transport.SendAsync(new JsonObject
        {
            ["method"] = method, ["params"] = new JsonArray(parameters)
        }, cancellationToken);

        using var document = JsonDocument.Parse(response);
        var result = document.RootElement.Require("result", JsonValueKind.Object);
        var error = result.Text("status") switch
        {
            "success" when !result.TryGetProperty("error", out _) => null,
            "error" => result.Text("error"),
            _ => throw new FormatException($"Invalid XRPL {method} response status.")
        };
        return new(result.Clone(), response, error);
    }
}

internal sealed record RpcResponse(JsonElement Result, string RawJson, string? Error)
{
    public void EnsureSuccess(string method)
    {
        if (Error is not null)
            throw new XrplRpcException(method, Error);
    }
}

internal static class XrplJson
{
    public static JsonElement Require(this JsonElement element, string name, JsonValueKind kind)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw new FormatException($"Expected XRPL field '{name}' to be {kind}.");

        return value;
    }

    public static string Text(this JsonElement element, string name)
    {
        var value = element.Require(name, JsonValueKind.String).GetString()!;
        return !string.IsNullOrWhiteSpace(value) ? value : throw new FormatException($"XRPL field '{name}' is empty.");
    }

    public static uint Number(this JsonElement element, string name) =>
        element.Require(name, JsonValueKind.Number).TryGetUInt32(out var number)
            ? number
            : throw new FormatException($"XRPL field '{name}' must be an unsigned 32-bit integer.");

    public static uint ValidatedLedger(this JsonElement result, uint? requested = null)
    {
        if (!result.TryGetProperty("validated", out var validated) || validated.ValueKind != JsonValueKind.True)
            throw new FormatException("XRPL evidence must be validated.");

        var index = result.Number("ledger_index");
        if (index == 0 || (requested.HasValue && index != requested.Value))
            throw new FormatException("XRPL response does not match the requested ledger.");

        return index;
    }

    public static uint LedgerIndex(long value) =>
        value is > 0 and <= uint.MaxValue ? (uint)value : throw new ArgumentOutOfRangeException(nameof(value), "Expected an XRPL ledger index.");

    public static void ValidateAsset(AssetId asset)
    {
        if (asset.IsNative != (asset.Currency == "XRP"))
            throw new ArgumentException("The native XRPL asset must be XRP, and issued assets must have a distinct currency code.", nameof(asset));
    }

    public static string Hash(this JsonElement element, string name)
    {
        var hash = element.Text(name);
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new FormatException($"XRPL field '{name}' must be a 256-bit hexadecimal hash.");

        return hash.ToUpperInvariant();
    }

    public static ExactQuantity Drops(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var drops)
            ? ExactQuantity.FromScaledInteger(drops, 6)
            : throw new FormatException("Expected an unsigned integer number of XRP drops within the supported range.");

    public static bool IsNegative(this ExactQuantity quantity) => quantity.ToScaledInteger(ExactQuantity.MaxScale).Sign < 0;

    public static EvidenceId Evidence(SourceNetworkId network, string kind, params string[] payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return new EvidenceId(network, $"{kind}:{Convert.ToHexString(SHA256.HashData(bytes))}");
    }
}

internal sealed class XrplMarkers
{
    private readonly List<JsonElement> _seen = [];

    public JsonNode? Next(JsonElement result)
    {
        // XRPL omits the marker on a terminal page. An explicit null is a malformed marker.
        if (!result.TryGetProperty("marker", out var marker))
            return null;

        var valid = marker.ValueKind switch
        {
            JsonValueKind.String => !string.IsNullOrWhiteSpace(marker.GetString()),
            JsonValueKind.Number => marker.TryGetUInt64(out _),
            JsonValueKind.Object => marker.EnumerateObject().Any(),
            _ => false
        };
        if (!valid)
            throw new FormatException("Malformed XRPL continuation marker.");
        if (_seen.Exists(previous => JsonElement.DeepEquals(previous, marker)))
            throw new FormatException("Repeated XRPL continuation marker.");

        _seen.Add(marker);
        return JsonNode.Parse(marker.GetRawText());
    }
}
