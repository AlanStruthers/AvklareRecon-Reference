using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

// Boundary search is logarithmic, never a seven-day sequential ledger scan.
public sealed class XrplOpeningReader(string endpoint) : IOpeningReader
{
    private sealed record Header(uint Index, string Hash, string Parent, DateTimeOffset Close, string FullHeader);
    public async Task<OpeningResult> ReadAsync(OpeningJob job, Func<string, byte[], CancellationToken, Task<byte[]>> exchange, CancellationToken token)
    {
        XrplPortfolioDeclarations.ValidateAddress(job.Address);
        if (job.OpeningDate.TimeOfDay != TimeSpan.Zero || job.OpeningDate.Kind==DateTimeKind.Local || string.IsNullOrWhiteSpace(job.Generation) || job.SessionId==Guid.Empty)
            throw new FormatException("UTC midnight and explicit generation/session binding required.");
        var headers = new Dictionary<uint, Header>();
        var indexesByHash = new Dictionary<string, uint>(StringComparer.Ordinal);
        async Task<RpcResponse> Rpc(string method, JsonObject args, string probe)
        {
            args["api_version"] = 2;
            var bytes = await exchange(probe, JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["method"] = method, ["params"] = new JsonArray(args) }), token);
            using var json = JsonDocument.Parse(bytes);
            static void Unique(JsonElement node)
            {
                if(node.ValueKind==JsonValueKind.Object){var keys=new HashSet<string>(StringComparer.Ordinal);foreach(var field in node.EnumerateObject()){if(!keys.Add(field.Name))throw new FormatException("Duplicate XRPL JSON field.");Unique(field.Value);}}
                else if(node.ValueKind==JsonValueKind.Array)foreach(var item in node.EnumerateArray())Unique(item);
            }
            Unique(json.RootElement);
            var r = json.RootElement.Require("result", JsonValueKind.Object);
            var error = r.Text("status") switch { "success" when !r.TryGetProperty("error", out _) => null, "error" => r.Text("error"), _ => throw new FormatException("RPC status.") };
            return new(r.Clone(), System.Text.Encoding.UTF8.GetString(bytes), error);
        }
        async Task<(JsonElement Info, uint Index, string Hash)> Identity(string probe)
        {
            var r = await Rpc("server_info", new(), probe); r.EnsureSuccess("server_info");
            var info = r.Result.Require("info", JsonValueKind.Object);
            if (info.Number("network_id") != 1) throw new FormatException("Testnet required.");
            var head = info.Require("validated_ledger", JsonValueKind.Object);
            var index = head.Number("seq");
            if (index == 0) throw new FormatException("Invalid validated head.");
            return (info, index, head.Hash("hash"));
        }
        async Task<Header> ReadHeader(uint index, string? hash = null)
        {
            if (hash is null && headers.Count >= 32) throw new InvalidDataException("Header probe limit.");
            var args = hash is null ? new JsonObject { ["ledger_index"] = index } : new JsonObject { ["ledger_hash"] = hash };
            var r = await Rpc("ledger", args, (hash is null ? "header:" : "recheck:") + index.ToString(CultureInfo.InvariantCulture));
            r.EnsureSuccess("ledger");
            var i = r.Result.ValidatedLedger(index);
            var h = r.Result.Require("ledger", JsonValueKind.Object);
            var digest = r.Result.Hash("ledger_hash");
            if ((hash is not null && digest != hash) || h.Hash("ledger_hash") != digest || h.Number("ledger_index") != i ||
                h.Require("closed", JsonValueKind.True).ValueKind != JsonValueKind.True || h.Number("close_time_resolution") == 0)
                throw new FormatException("Conflicting header.");
            var header = new Header(i, digest, h.Hash("parent_hash"),
                new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(h.Number("close_time")), h.GetRawText());
            if (hash is null)
            {
                if (!indexesByHash.TryAdd(digest, index)) throw new FormatException("Ledger hash repeated at another index.");
                headers.Add(index, header);
            }
            else
            {
                using var original = JsonDocument.Parse(headers[index].FullHeader);
                if (!JsonElement.DeepEquals(original.RootElement, h)) throw new FormatException("Boundary changed.");
            }
            return header;
        }
        OpeningResult Result(string outcome, bool complete, Header? p = null, Header? f = null, IReadOnlyList<OpeningAsset>? assets = null) =>
            new(outcome, complete, job.Generation, job.SessionId, endpoint, "opening-reader-2", "opening-policy-2", "EndpointAttested",
                "CreationDeletionRecreationAndResetContinuityUnknown", p?.Index, p?.Hash, f?.Index, f?.Hash, assets ?? [],
                complete ? assets!.Count==1 ? "TrustLineAbsent" : "Observed" : "NotAssessed");
        var identity = await Identity("identity");
        // A continuous advertised range is an endpoint availability claim, not history completeness.
        var range = identity.Info.Text("complete_ledgers").Split('-');
        if (range.Length != 2 || !uint.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var earliest) ||
            !uint.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out var latest) || earliest == 0 || latest <= earliest)
            return Result("HistoricalStateUnavailable", false);
        if (identity.Index <= earliest || identity.Index > latest) return Result("HistoricalStateUnavailable", false);
        var high = await ReadHeader(identity.Index);
        if (identity.Hash != high.Hash) throw new FormatException("Identity and pinned validated header disagree.");
        var low = await ReadHeader(earliest);
        var target = new DateTimeOffset(DateTime.SpecifyKind(job.OpeningDate, DateTimeKind.Utc));
        if (low.Close >= target || high.Close < target) return Result("HistoricalStateUnavailable", false);
        while (high.Index - low.Index > 1)
        {
            var middle = await ReadHeader(low.Index + (high.Index - low.Index) / 2);
            if (middle.Close < low.Close || middle.Close > high.Close) throw new FormatException("Nonmonotonic close times.");
            if (middle.Close < target) low = middle; else high = middle;
        }
        if (high.Parent != low.Hash) throw new FormatException("Broken predecessor chain.");
        async Task<bool> RecheckBoundary()
        {
            // Advancing heads and changing availability do not invalidate pinned historical reads.
            // These checks detect contradictory evidence without establishing generation continuity.
            await ReadHeader(low.Index, low.Hash);
            await ReadHeader(high.Index, high.Hash);
            var finalIdentity = await Identity("identity_final");
            return finalIdentity.Index >= identity.Index &&
                (!headers.TryGetValue(finalIdentity.Index, out var observed) || observed.Hash == finalIdentity.Hash) &&
                (!indexesByHash.TryGetValue(finalIdentity.Hash, out var seenIndex) || seenIndex == finalIdentity.Index);
        }
        bool Bound(JsonElement r) => r.ValidatedLedger(low.Index) == low.Index && r.Hash("ledger_hash") == low.Hash;
        var info = await Rpc("account_info", new() { ["account"] = job.Address, ["ledger_hash"] = low.Hash }, "account_info");
        if (info.Error == "actNotFound")
        {
            var r = info.Result;
            // Unbound errors cannot establish absence. Malformed bound fields fail closed as unavailable.
            var bound = r.TryGetProperty("validated", out var v) && v.ValueKind == JsonValueKind.True &&
                r.TryGetProperty("ledger_index", out var i) && i.ValueKind==JsonValueKind.Number && i.TryGetUInt32(out var n) && n == low.Index &&
                r.TryGetProperty("ledger_hash", out var h) && h.ValueKind==JsonValueKind.String && h.GetString() == low.Hash &&
                r.TryGetProperty("account", out var a) && a.ValueKind==JsonValueKind.String && a.GetString() == job.Address;
            if (!bound) return Result("HistoricalStateUnavailable", false, low, high);
            return Result(await RecheckBoundary() ? "AccountAbsent" : "GenerationOrSessionChanged", false, low, high);
        }
        if (info.Error is not null) return Result("HistoricalStateUnavailable", false, low, high);
        if (!Bound(info.Result)) throw new FormatException("Unpinned account state.");
        var root = info.Result.Require("account_data", JsonValueKind.Object);
        if (root.Text("Account") != job.Address) throw new FormatException("Account mismatch.");
        var dropsText = root.Text("Balance");
        if (dropsText.Any(c => !char.IsAsciiDigit(c))) throw new FormatException("Non-ASCII drops.");
        var drops = XrplJson.Drops(dropsText).ToScaledInteger(6).ToString(CultureInfo.InvariantCulture);
        var assets = new List<OpeningAsset> { new("XRP", null, drops, "drops", "Native") };
        var identities = new HashSet<(string, string)>(); var markers = new XrplMarkers(); JsonNode? marker = null;
        var unsupported = false;
        for (var page = 0; ; page++)
        {
            if (page == 16) return Result("IncompletePagination", false, low, high, assets);
            var args = new JsonObject { ["account"] = job.Address, ["ledger_hash"] = low.Hash, ["limit"] = 400 };
            if (marker is not null) args["marker"] = marker;
            var lines = await Rpc("account_lines", args, "lines:" + page);
            if (lines.Error is not null) return Result("HistoricalStateUnavailable", false, low, high, assets);
            if (!Bound(lines.Result) || lines.Result.Text("account") != job.Address) throw new FormatException("Unpinned lines.");
            foreach (var line in lines.Result.Require("lines", JsonValueKind.Array).EnumerateArray())
            {
                var currency = line.Text("currency"); var peer = line.Text("account"); var text = line.Text("balance");
                if (text.Any(c => !char.IsAsciiDigit(c) && c is not '-' and not '.' and not '+' and not 'e' and not 'E')) throw new FormatException("Non-ASCII amount.");
                OpeningDeclaration canonical;
                try { canonical = XrplPortfolioDeclarations.Canonicalize(new(currency, peer, text)); }
                catch(Exception e) when(e is ArgumentException or OverflowException){return Result("UnsupportedInterpretation",false,low,high,assets);}
                if (peer == job.Address || !identities.Add((currency, peer))) throw new FormatException("Duplicate or self trust line.");
                if (assets.Count == 16) return Result("UnsupportedAssetLimit", false, low, high, assets);
                var liability = canonical.Quantity.StartsWith('-'); unsupported |= liability;
                assets.Add(new(currency, peer, canonical.Quantity, "issued-units", liability ? "IssuerLiabilityUnsupported" : "HolderClaim"));
            }
            try { marker = markers.Next(lines.Result); }
            catch (FormatException) { return Result("IncompletePagination", false, low, high, assets); }
            if (marker is null) break;
        }
        if (!await RecheckBoundary())
            return Result("GenerationOrSessionChanged", false, low, high, assets);
        return Result(unsupported ? "UnsupportedInterpretation" : "Complete", !unsupported, low, high, assets);
    }
}
