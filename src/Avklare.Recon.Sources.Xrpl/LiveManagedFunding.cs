using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Avklare.Recon.Application;

namespace Avklare.Recon.Sources.Xrpl;

public sealed class LiveManagedFunding : IManagedFundingTransport, IManagedFundingObserver
{
    public const string Generation = "testnet-checkpoint-80594-80595";
    private const string ParentHash = "A47DD97D9E18CEAF64155FAC0D8EC580E228B1061C3D20FA0534D145302DA662";
    private const string ChildHash = "164E17D06C7BFA0864B2210B6CF1B600A00DC9EC0C8367084FF11F3026D2AB40";
    private const uint ChildIndex = 80595;
    private const uint ObservationWindow = 16;
    private static readonly Uri RpcEndpoint = new(XrplTestnetTransport.RippleEndpoint);
    private static readonly Uri FaucetEndpoint = new(OfflineManagedFunding.FaucetEndpoint);
    private readonly ManagedHttpPost _read;
    private readonly ManagedHttpPost? _dispatch;

    private LiveManagedFunding() : this(ManagedFundingHttp.PostOnceAsync, null) { }
    internal LiveManagedFunding(ManagedHttpPost read, ManagedHttpPost? dispatch)
    {
        _read = read;
        _dispatch = dispatch;
    }

    // The C1 construction path has no capability to dispatch a live faucet request.
    public static LiveManagedFunding CreateReadOnly() => new();

    internal static LiveManagedFunding CreateControlledDispatch() =>
        new(ManagedFundingHttp.PostOnceAsync, ManagedFundingHttp.PostOnceAsync);

    public async Task<FundingAnchor> PinAsync(string generation, string address, string amountDrops, CancellationToken token)
    {
        CheckIntent(generation, address);
        _ = Drops(amountDrops, positive: true);
        using var deadline = Deadline(token);
        var pass = new ReadPass(_read, deadline.Token);
        try
        {
            var head = await QualifyAsync(pass);
            await HeaderAsync(pass, head.Hash, head.Index);
            return new(generation, head.Index, head.Hash, pass.Evidence("EndpointAttestedGeneration"));
        }
        catch (Exception ex) when (Unavailable(ex) && !token.IsCancellationRequested)
        {
            throw new InvalidDataException("Testnet checkpoint or live head could not be qualified.");
        }
    }

    public async Task<FundingReceipt> FundAsync(string address, string amountDrops, CancellationToken token)
    {
        if (_dispatch is null) throw new InvalidOperationException("Live faucet dispatch is disabled in C1.");
        ValidateAddress(address);
        var drops = Drops(amountDrops, positive: true);
        var amount = (drops / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { destination = address, xrpAmount = amount });
        try
        {
            var reply = await _dispatch(FaucetEndpoint, request, 16384, token);
            var outcome = Acknowledges(reply, address) ? "Acknowledged" : "Unknown";
            // The reviewed provider contract does not define a transaction-hash field.
            return new(outcome, null, JsonSerializer.Serialize(new
            {
                endpoint = FaucetEndpoint.AbsoluteUri, destination = address, xrpAmount = amount, reply.Status, reply.IsJson, reply.Complete,
                responseHash = Digest(reply.Body), outcome
            }));
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return new("Unknown", null, JsonSerializer.Serialize(new
            {
                endpoint = FaucetEndpoint.AbsoluteUri, destination = address, xrpAmount = amount, outcome = "TransportUnknown"
            }));
        }
    }

    private static bool Acknowledges(ManagedHttpReply reply, string address)
    {
        if (reply.Status is < 200 or >= 300 || !reply.IsJson || !reply.Complete || !Utf8.IsValid(reply.Body)) return false;
        try
        {
            using var json = JsonDocument.Parse(reply.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                !json.RootElement.TryGetProperty("error", out _) &&
                json.RootElement.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object &&
                account.TryGetProperty("classicAddress", out var destination) && destination.ValueKind == JsonValueKind.String &&
                destination.ValueEquals(address);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<FundingObservation> ObserveAsync(string address, FundingAnchor anchor, string? acknowledgedHash, CancellationToken token)
    {
        CheckIntent(anchor.Generation, address);
        if (!IsHash(anchor.Hash) || (acknowledgedHash is not null && !IsHash(acknowledgedHash)))
            throw new InvalidDataException("Invalid managed funding reference.");
        var start = XrplJson.LedgerIndex(anchor.Index);
        using var deadline = Deadline(token);
        var pass = new ReadPass(_read, deadline.Token);
        try
        {
            var head = await QualifyAsync(pass);
            if (head.Index < start || start < ChildIndex ||
                head.Index == start && head.Hash != anchor.Hash)
                throw new InvalidDataException("Operational anchor conflicts with Testnet.");
            await HeaderAsync(pass, anchor.Hash, start);
            if (head.Index == start) return new("Unresolved", Evidence: pass.Evidence("NoNewValidatedLedger"));
            var last = (uint)Math.Min(head.Index, (long)start + ObservationWindow);
            var found = await FindCreditAsync(pass, address, start + 1, last, acknowledgedHash);
            if (found is null) return new("Unresolved", Evidence: pass.Evidence("NoUniqueCredit"));

            var ledgerHash = found.LedgerHash!;
            if (found.LedgerIndex == head.Index && ledgerHash != head.Hash)
                throw new InvalidDataException("Funding ledger conflicts with the sampled head.");
            for (var i = (uint)found.LedgerIndex!.Value; i > start; i--)
                ledgerHash = await HeaderAsync(pass, ledgerHash, i);
            if (ledgerHash != anchor.Hash)
                throw new InvalidDataException("Funding ledger does not descend from the operational anchor.");
            return found with { Evidence = pass.Evidence("EndpointAttestedCredit") };
        }
        catch (Exception ex) when (Unavailable(ex) && !token.IsCancellationRequested)
        {
            return new("Unresolved", Evidence: pass.Evidence("RequiredEvidenceUnavailable"));
        }
    }

    private static async Task<(uint Index, string Hash)> QualifyAsync(ReadPass pass)
    {
        var info = (await pass.RpcAsync("server_info", new())).Require("info", JsonValueKind.Object);
        if (info.Number("network_id") != 1) throw new InvalidDataException("Unexpected Testnet network.");
        var validated = info.Require("validated_ledger", JsonValueKind.Object);
        var head = (Index: validated.Number("seq"), Hash: validated.Hash("hash"));
        pass.Public(new { networkId = 1, head.Index, head.Hash });
        await HeaderAsync(pass, ParentHash, ChildIndex - 1);
        if (await HeaderAsync(pass, ChildHash, ChildIndex) != ParentHash ||
            head.Index < ChildIndex || head.Index == ChildIndex && head.Hash != ChildHash)
            throw new InvalidDataException("Approved Testnet checkpoint conflicts with the endpoint.");
        return head;
    }

    private static async Task<string> HeaderAsync(ReadPass pass, string hash, uint index)
    {
        var result = await pass.RpcAsync("ledger", new() { ["ledger_hash"] = hash, ["transactions"] = false });
        var ledger = result.Require("ledger", JsonValueKind.Object);
        if (result.ValidatedLedger(index) != index || result.Hash("ledger_hash") != hash ||
            ledger.Require("closed", JsonValueKind.True).ValueKind != JsonValueKind.True)
            throw new InvalidDataException("Required validated header conflicts with the request.");
        XrplTransactionTree.CheckJsonHeader(result);
        var parent = ledger.Hash("parent_hash");
        pass.Public(new
        {
            index, hash, parent, transactionRoot = ledger.Hash("transaction_hash"),
            accountRoot = ledger.Hash("account_hash"), totalDrops = ledger.Text("total_coins"),
            closeTime = ledger.Number("close_time"), parentCloseTime = ledger.Number("parent_close_time"),
            closeResolution = ledger.Number("close_time_resolution"), closeFlags = ledger.Number("close_flags")
        });
        return parent;
    }

    private static async Task<FundingObservation?> FindCreditAsync(ReadPass pass, string address, uint first, uint last, string? acknowledgedHash)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenMarkers = new HashSet<(uint Ledger, uint Sequence)>();
        JsonNode? marker = null;
        FundingObservation? result = null;
        for (var page = 0; page < 8; page++)
        {
            var args = new JsonObject
            {
                ["account"] = address, ["ledger_index_min"] = first, ["ledger_index_max"] = last,
                ["binary"] = false, ["forward"] = true, ["limit"] = 16
            };
            if (marker is not null) args.Add("marker", marker);
            var response = await pass.RpcAsync("account_tx", args);
            if (response.Text("account") != address || response.Number("ledger_index_min") != first ||
                response.Number("ledger_index_max") != last ||
                response.Require("validated", JsonValueKind.True).ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Funding observation interval unavailable.");
            var rows = response.Require("transactions", JsonValueKind.Array);
            if (rows.GetArrayLength() > 32) throw new InvalidDataException("Funding observation page too large.");
            var credits = new List<FundingObservation>();
            foreach (var row in rows.EnumerateArray())
            {
                var index = row.ValidatedLedger();
                var hash = row.Hash("hash");
                if (index < first || index > last || !seen.Add(hash))
                    throw new InvalidDataException("Duplicate or out-of-window funding evidence.");
                var credit = DirectCredit(row, address, hash, index, acknowledgedHash);
                if (credit is null) continue;
                if (result is not null) throw new InvalidDataException("Ambiguous funding credits.");
                credits.Add(credit);
                result = credit;
            }
            pass.Public(new { first, last, count = rows.GetArrayLength(), credits });
            if (!response.TryGetProperty("marker", out var next)) return result;
            if (next.ValueKind != JsonValueKind.Object || next.EnumerateObject().Count() != 2)
                throw new InvalidDataException("Unsupported funding continuation marker.");
            var locator = (Ledger: next.Number("ledger"), Sequence: next.Number("seq"));
            if (locator.Ledger < first || locator.Ledger > last || !seenMarkers.Add(locator))
                throw new InvalidDataException("Invalid or repeated funding continuation marker.");
            marker = new JsonObject { ["ledger"] = locator.Ledger, ["seq"] = locator.Sequence };
        }
        throw new InvalidDataException("Funding history page budget exhausted.");
    }

    private static FundingObservation? DirectCredit(JsonElement row, string address, string hash, uint index, string? acknowledgedHash)
    {
        var tx = row.Require("tx_json", JsonValueKind.Object);
        if (tx.Text("TransactionType") != "Payment" || tx.Text("Destination") != address) return null;
        var meta = row.Require("meta", JsonValueKind.Object);
        if (meta.Text("TransactionResult") != "tesSUCCESS") return null;
        if (tx.TryGetProperty("Flags", out _) && (tx.Number("Flags") & 0x00020000) != 0 ||
            tx.EnumerateObject().Any(p => p.Name is "Paths" or "SendMax" or "DeliverMin" or "Sponsor" or "Delegate" or "SponsorFlags"))
            throw new InvalidDataException("Unsupported funding payment semantics.");
        var amount = tx.Text("DeliverMax");
        var delivered = meta.Text("delivered_amount");
        var fee = tx.Text("Fee");
        var sender = tx.Text("Account");
        ValidateAddress(sender);
        if (sender == address || Drops(amount, true) != Drops(delivered, true))
            throw new InvalidDataException("Funding payment amount or sender conflicts.");
        _ = Drops(fee, false);
        return new(acknowledgedHash == hash ? "Attributable" : "Observed", hash, row.Hash("ledger_hash"), index,
            address, sender, delivered, fee);
    }

    private static void CheckIntent(string generation, string address)
    {
        if (generation != Generation) throw new InvalidDataException("Unexpected managed Testnet generation.");
        ValidateAddress(address);
    }

    private static void ValidateAddress(string address) => XrplTestnetSession.ValidateScope(address, "XRP", null, 2, 2);
    private static bool IsHash(string hash) => hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool Unavailable(Exception ex) => ex is FormatException or InvalidDataException or JsonException or
        HttpRequestException or IOException or OperationCanceledException or ArgumentException;
    private static CancellationTokenSource Deadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        return deadline;
    }

    private static long Drops(string value, bool positive) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) &&
        quantity >= (positive ? 1 : 0) && quantity <= 100_000_000_000_000_000 &&
        quantity.ToString(CultureInfo.InvariantCulture) == value
            ? quantity : throw new InvalidDataException("Noncanonical funding amount.");

    private sealed class ReadPass(ManagedHttpPost send, CancellationToken token)
    {
        private readonly List<Exchange> _exchanges = [];
        private int _remaining = 2 * 1024 * 1024;

        private sealed record Exchange(JsonObject Request)
        {
            public int? Status { get; set; }
            public int Bytes { get; set; }
            public string? ResponseHash { get; set; }
            public object? Projection { get; set; }
        }

        public string Evidence(string outcome) => JsonSerializer.Serialize(new
        {
            source = "XRPLTestnetEndpoint", endpoint = RpcEndpoint.AbsoluteUri, checkpointAncestryVerified = false,
            outcome, exchanges = _exchanges
        });

        public void Public(object projection) => _exchanges[^1].Projection = projection;

        public async Task<JsonElement> RpcAsync(string method, JsonObject args)
        {
            if (_exchanges.Count >= 24 || _remaining <= 0)
                throw new InvalidDataException("Funding read budget exhausted.");
            args["api_version"] = 2;
            var request = new JsonObject { ["method"] = method, ["params"] = new JsonArray(args) };
            var exchange = new Exchange(request);
            _exchanges.Add(exchange);
            var reply = await send(RpcEndpoint, JsonSerializer.SerializeToUtf8Bytes(request), Math.Min(_remaining, 512 * 1024), token);
            _remaining -= reply.Body.Length;
            exchange.Status = reply.Status;
            exchange.Bytes = reply.Body.Length;
            exchange.ResponseHash = Digest(reply.Body);
            if (_remaining < 0 || reply.Status != 200 || !reply.IsJson || !reply.Complete)
                throw new InvalidDataException("Required funding RPC response unavailable.");
            using var document = JsonDocument.Parse(reply.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var result = document.RootElement.Require("result", JsonValueKind.Object);
            if (result.Text("status") != "success" || result.TryGetProperty("error", out _))
                throw new InvalidDataException("Required funding RPC result unavailable.");
            return result.Clone();
        }
    }
}
