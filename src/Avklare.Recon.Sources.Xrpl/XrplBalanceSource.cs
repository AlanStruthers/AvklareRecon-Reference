using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public enum XrplBalanceStatus
{
    Observed,
    AccountAbsent,
    TrustLineAbsent,
    HistoricalStateUnavailable
}

public sealed record XrplBalanceRead(
    XrplBalanceStatus Status, BalanceObservation? Observation, uint? OwnerCount, ImmutableArray<string> RawResponses);

public sealed class XrplBalanceSource(IXrplTransport transport, IReadOnlyDictionary<uint, string>? ledgerHashes = null)
    : IBalanceObservationSource
{
    private readonly XrplRpc _rpc = new(transport);
    private readonly XrplLedgerSource _ledgers = new(transport);

    public async Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken = default) =>
        (await ReadAsync(accountAsset, sequence, cancellationToken)).Observation;

    public async Task<BalanceEvidence> ReadEvidenceAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken)
    {
        var read = await ReadAsync(accountAsset, sequence, cancellationToken);
        return new BalanceEvidence(read.Observation, JsonSerializer.Serialize(read.RawResponses));
    }

    public async Task<XrplBalanceRead> ReadAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken = default)
    {
        var ledger = XrplJson.LedgerIndex(sequence);
        var account = accountAsset.Account.Value;
        var asset = accountAsset.Asset;
        XrplJson.ValidateAsset(asset);

        var method = asset.IsNative ? "account_info" : "account_lines";
        var issuerSide = asset.Issuer == account;
        var markers = new XrplMarkers();
        var raw = ImmutableArray.CreateBuilder<string>();
        var peers = new HashSet<string>(StringComparer.Ordinal);
        var balance = default(ExactQuantity);
        JsonNode? marker = null;
        var pageCount = 0;
        var pinned = ledgerHashes?[ledger];
        do
        {
            if (pinned is not null && ++pageCount > 16)
                throw new InvalidDataException("XRPL historical balance exceeded 16 pages. Use a more specific account and issuer scope.");
            var parameters = new JsonObject { ["account"] = account, ["ledger_index"] = ledger };
            if (pinned is not null)
            {
                parameters.Remove("ledger_index");
                parameters["ledger_hash"] = pinned;
            }
            if (!asset.IsNative && !issuerSide)
                parameters["peer"] = asset.Issuer;
            if (marker is not null)
                parameters["marker"] = marker;

            var response = await _rpc.ReadAsync(method, parameters, cancellationToken);
            raw.Add(response.RawJson);
            if (response.Error == "lgrNotFound")
                return new(XrplBalanceStatus.HistoricalStateUnavailable, null, null, raw.ToImmutable());

            var result = response.Result;
            if (response.Error == "actNotFound" && pinned is not null)
            {
                if (marker is null && ConfirmsPinnedAccountAbsence(result, ledger, pinned, account))
                    return CreateRead(accountAsset, ledger, XrplBalanceStatus.AccountAbsent, default, null, raw.ToImmutable());

                return new(XrplBalanceStatus.HistoricalStateUnavailable, null, null, raw.ToImmutable());
            }

            if (response.Error == "actNotFound" && marker is null)
            {
                if ((result.TryGetProperty("ledger_index", out _) && result.Number("ledger_index") != ledger) ||
                    (result.TryGetProperty("validated", out var validated) && validated.ValueKind != JsonValueKind.True))
                    throw new FormatException("XRPL account absence was not observed at the requested validated ledger.");
                // Preserve the sequence-only offline fixture contract.
                if (!result.TryGetProperty("ledger_index", out _) || !result.TryGetProperty("validated", out _))
                {
                    try
                    {
                        var header = await _ledgers.ReadHeaderAsync(ledger, cancellationToken);
                        raw.Add(header.RawJson);
                    }
                    catch (XrplRpcException ex) when (ex.Code == "lgrNotFound")
                    {
                        return new(XrplBalanceStatus.HistoricalStateUnavailable, null, null, raw.ToImmutable());
                    }
                }
                return CreateRead(accountAsset, ledger, XrplBalanceStatus.AccountAbsent, default, null, raw.ToImmutable());
            }

            response.EnsureSuccess(method);
            result.ValidatedLedger(ledger);
            if (pinned is not null && result.Hash("ledger_hash") != pinned)
                throw new FormatException("XRPL historical balance returned the wrong ledger hash.");
            if (asset.IsNative)
            {
                var root = result.Require("account_data", JsonValueKind.Object);
                if (root.Text("Account") != account)
                    throw new FormatException("XRPL account_info returned the wrong account.");
                return CreateRead(accountAsset, ledger, XrplBalanceStatus.Observed,
                    XrplJson.Drops(root.Text("Balance")), root.Number("OwnerCount"), raw.ToImmutable());
            }

            if (result.Text("account") != account)
                throw new FormatException("XRPL account_lines returned the wrong account.");
            foreach (var line in result.Require("lines", JsonValueKind.Array).EnumerateArray())
            {
                var peer = line.Text("account");
                if (pinned is not null && !issuerSide && peer != asset.Issuer)
                    throw new FormatException("XRPL account_lines returned a peer other than the requested issuer.");
                if (line.Text("currency") != asset.Currency || (!issuerSide && asset.Issuer != peer))
                    continue;

                if (peer == account || !peers.Add(peer))
                    throw new FormatException("Unexpected or duplicate XRPL trust line.");
                var quantity = ExactQuantity.Parse(line.Text("balance"));
                // Positive balances are claims on the peer. Negative balances are liabilities issued by this account.
                if (issuerSide == quantity.IsNegative())
                    balance += quantity;
            }

            marker = markers.Next(result);
        }
        while (marker is not null);

        return CreateRead(accountAsset, ledger, peers.Count == 0 ? XrplBalanceStatus.TrustLineAbsent : XrplBalanceStatus.Observed,
            balance, null, raw.ToImmutable());
    }

    private static bool ConfirmsPinnedAccountAbsence(JsonElement result, uint ledger, string hash, string account) =>
        result.TryGetProperty("validated", out var validated) && validated.ValueKind == JsonValueKind.True &&
        result.TryGetProperty("ledger_index", out var index) && index.ValueKind == JsonValueKind.Number &&
        index.TryGetUInt32(out var sequence) && sequence == ledger &&
        result.TryGetProperty("ledger_hash", out var ledgerHash) && ledgerHash.ValueKind == JsonValueKind.String &&
        string.Equals(ledgerHash.GetString(), hash, StringComparison.OrdinalIgnoreCase) &&
        hash.Length == 64 && hash.All(Uri.IsHexDigit) &&
        result.TryGetProperty("account", out var address) && address.ValueKind == JsonValueKind.String &&
        string.Equals(address.GetString(), account, StringComparison.Ordinal);

    private static XrplBalanceRead CreateRead(AccountAsset scope, uint ledger, XrplBalanceStatus status,
        ExactQuantity quantity, uint? owners, ImmutableArray<string> raw)
    {
        var reference = XrplJson.Evidence(scope.Account.Network, "balance",
            [scope.Account.Value, scope.Asset.Currency, scope.Asset.Issuer ?? "", ledger.ToString(System.Globalization.CultureInfo.InvariantCulture), .. raw]);
        return new(status, new BalanceObservation(scope, ledger, quantity, reference), owners, raw);
    }
}
