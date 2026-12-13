using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplExperimentRecord(uint Ledger, string Id);
public sealed class XrplAuthenticatedTransaction
{
    internal XrplAuthenticatedTransaction(XrplExperimentRecord record, string ledgerHash, string transaction, string metadata)
        => (Record, LedgerHash, Transaction, Metadata) = (record, ledgerHash, transaction, metadata);

    public XrplExperimentRecord Record { get; }
    public string LedgerHash { get; }
    public string Transaction { get; }
    public string Metadata { get; }
}
public sealed record XrplExperimentLedger(uint Ledger, string Hash, string ParentHash, string TransactionRoot);
public sealed record XrplExperimentRelevance(bool? Relevant, string? Reason);
public sealed record XrplExperimentUnresolved(XrplExperimentRecord Record, string? Reason);
public sealed record XrplExperimentComparison(
    XrplExperimentRecord[] Missing, XrplExperimentRecord[] Unexpected, XrplExperimentRecord[] UnresolvedIndexRows);

/// <summary>Read-only experiment. Results have no connection to durable capture or eligibility.</summary>
public sealed class XrplLedgerExperiment
{
    public const int MaxTransactions = 4096;
    public const int MaxAggregateBytes = 16 * 1024 * 1024;
    public const int MaxAttempts = 176;
    private const int MaxAccountPages = 16;

    private readonly XrplTestnetTransport _transport;
    private readonly RecordedTransport _recorded;
    private readonly XrplTestnetSession _session;
    private readonly XrplLedgerSource _headers;
    private readonly Stopwatch _elapsed = new();
    private readonly List<XrplExperimentLedger> _pinned = [];
    private readonly List<XrplExperimentLedger> _matchedRoots = [];

    public XrplLedgerExperiment(HttpClient client, string endpoint, Action<string, string> recordResponse)
    {
        _transport = new(client, endpoint, MaxAttempts, MaxAggregateBytes);
        _recorded = new(_transport, recordResponse);
        _session = new(_recorded, _transport.Endpoint);
        _headers = new(_recorded);
    }

    public string Session => _session.Network.Network;
    public Uri Endpoint => _transport.Endpoint;
    public TimeSpan Elapsed => _elapsed.Elapsed;
    public int RpcAttempts => _transport.Attempts;
    public int ResponseBytes => _transport.BytesReceived;
    public int TransactionCount { get; private set; }
    public bool EnumerationComplete { get; private set; }
    public bool BoundariesRechecked { get; private set; }
    public IReadOnlyList<XrplExperimentLedger> Pinned => _pinned.AsReadOnly();
    public IReadOnlyList<XrplExperimentLedger> MatchedRoots => _matchedRoots.AsReadOnly();
    public XrplExperimentRecord[] Relevant { get; private set; } = [];
    public XrplExperimentUnresolved[] Unresolved { get; private set; } = [];
    public XrplExperimentRecord[] Indexed { get; private set; } = [];
    public IReadOnlyList<XrplExperimentRecord> AuthenticatedRecords { get; private set; } = [];
    public IReadOnlyList<XrplAuthenticatedTransaction> AuthenticatedTransactions { get; private set; } = [];

    public async Task<XrplExperimentComparison> RunAsync(string account, uint first, uint last,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<XrplExperimentRelevance[]>> classify,
        CancellationToken cancellationToken)
    {
        XrplTestnetSession.ValidateScope(account, "XRP", null, first, last);
        if (_elapsed.ElapsedTicks != 0)
            throw new InvalidOperationException("Start a fresh experiment for each interval.");
        _elapsed.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(XrplTestnetSession.RunTimeout);
        var token = deadline.Token;
        try
        {
            var before = await _session.ReadIdentityAsync(token);
            XrplTestnetSession.RequireAvailable(before, first - 1, last);
            for (var index = (long)first - 1; index <= last; index++)
            {
                var header = await ReadHeaderAsync(before, (uint)index, token);
                if (_pinned.Count > 0 && header.ParentHash != _pinned[^1].Hash)
                    throw new FormatException("The pinned Testnet headers have a discontinuous parent chain.");
                _pinned.Add(header);
            }

            var transactions = new List<XrplAuthenticatedTransaction>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ledger in _pinned.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                var raw = await _transport.ReadBinaryLedgerAsync(ledger.Hash, token);
                _recorded.Record($"ledger-binary-{ledger.Ledger}", raw);
                using var document = JsonDocument.Parse(raw);
                var result = document.RootElement.Require("result", JsonValueKind.Object);
                if (result.Text("status") != "success")
                    throw new XrplRpcException("ledger (binary)", result.Text("error"));
                result.ValidatedLedger(ledger.Ledger);
                if (result.Hash("ledger_hash") != ledger.Hash)
                    throw new FormatException("Binary history returned a different ledger hash.");
                var body = result.Require("ledger", JsonValueKind.Object);
                body.Require("closed", JsonValueKind.True);
                XrplTransactionTree.CheckBinaryHeader(body.Text("ledger_data"), ledger);
                var rows = body.Require("transactions", JsonValueKind.Array);
                if (rows.GetArrayLength() > MaxTransactions - TransactionCount)
                    throw new InvalidDataException($"The experiment exceeded {MaxTransactions} transactions. Narrow the interval.");
                TransactionCount += rows.GetArrayLength();
                foreach (var transaction in AuthenticateLedger(rows, ledger, token))
                {
                    if (!seen.Add(transaction.Record.Id))
                        throw new FormatException($"Duplicate XRPL transaction ID {transaction.Record.Id}.");
                    transactions.Add(transaction);
                }
                _matchedRoots.Add(ledger);
            }
            EnumerationComplete = true;
            AuthenticatedRecords = Array.AsReadOnly(transactions.Select(tx => tx.Record).ToArray());

            var classifications = transactions.Count == 0 ? [] :
                await classify(account, transactions.Select(tx => tx.Metadata).ToArray(), token);
            if (classifications.Length != transactions.Count)
                throw new InvalidDataException("The XRPL metadata codec returned an incomplete classification.");
            Relevant = transactions.Where((_, i) => classifications[i].Relevant == true).Select(tx => tx.Record).ToArray();
            Unresolved = transactions.Select((tx, i) => (tx.Record, classifications[i]))
                .Where(tx => tx.Item2.Relevant is null).Select(tx => new XrplExperimentUnresolved(tx.Record, tx.Item2.Reason)).ToArray();

            Indexed = await ReadIndexAsync(account, first, last, token);
            var after = await _session.ReadIdentityAsync(token);
            if (after.Head < before.Head || after.Head == before.Head && after.HeadHash != before.HeadHash)
                throw new FormatException("XRPL Testnet validated head changed lineage during the experiment.");
            XrplTestnetSession.RequireAvailable(after, first - 1, last);
            if (await ReadHeaderAsync(after, first - 1, token) != _pinned[0] ||
                await ReadHeaderAsync(after, last, token) != _pinned[^1])
                throw new FormatException("XRPL Testnet boundaries or lineage changed during the experiment.");
            BoundariesRechecked = true;
            AuthenticatedTransactions = transactions.AsReadOnly();
            return Compare(Relevant, Unresolved.Select(tx => tx.Record), Indexed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The 120-second XRPL experiment deadline expired.");
        }
        finally
        {
            _elapsed.Stop();
        }
    }

    internal static IReadOnlyList<XrplAuthenticatedTransaction> AuthenticateLedger(JsonElement rows,
        XrplExperimentLedger ledger, CancellationToken token)
    {
        var leaves = new List<XrplTreeTransaction>();
        var transactions = new List<XrplAuthenticatedTransaction>();
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var leaf = XrplTransactionTree.Read(row);
            leaves.Add(leaf);
            transactions.Add(new(new(ledger.Ledger, leaf.Id), ledger.Hash, row.Text("tx_blob"), leaf.Metadata));
        }
        if (XrplTransactionTree.Root(leaves) != ledger.TransactionRoot)
            throw new FormatException($"Transaction root mismatch at ledger {ledger.Ledger}.");
        return transactions.AsReadOnly();
    }

    internal static XrplExperimentComparison Compare(IEnumerable<XrplExperimentRecord> relevant,
        IEnumerable<XrplExperimentRecord> unresolved, IEnumerable<XrplExperimentRecord> indexed)
    {
        var unknown = unresolved.ToHashSet();
        return new(relevant.Except(indexed).ToArray(), indexed.Except(relevant).Except(unknown).ToArray(),
            indexed.Where(unknown.Contains).ToArray());
    }

    private async Task<XrplExperimentLedger> ReadHeaderAsync(XrplTestnetIdentity identity, uint index, CancellationToken token)
    {
        var header = await _headers.ReadHeaderAsync(index, token);
        XrplTestnetSession.ConfirmHead(identity, header);
        using var document = JsonDocument.Parse(header.RawJson);
        var ledger = document.RootElement.GetProperty("result").GetProperty("ledger");
        return new(index, header.Hash.ToUpperInvariant(), ledger.Hash("parent_hash"), ledger.Hash("transaction_hash"));
    }

    private async Task<XrplExperimentRecord[]> ReadIndexAsync(string account, uint first, uint last, CancellationToken token)
    {
        var rpc = new XrplRpc(_recorded);
        var markers = new XrplMarkers();
        var records = new Dictionary<string, XrplExperimentRecord>(StringComparer.Ordinal);
        var hashes = _pinned.Skip(1).ToDictionary(ledger => ledger.Ledger, ledger => ledger.Hash);
        JsonNode? marker = null;
        for (var page = 0; page < MaxAccountPages; page++)
        {
            var request = new JsonObject
            {
                ["account"] = account, ["ledger_index_min"] = first, ["ledger_index_max"] = last,
                ["forward"] = true, ["limit"] = 200
            };
            if (marker is not null)
                request["marker"] = marker;
            var response = await rpc.ReadAsync("account_tx", request, token);
            response.EnsureSuccess("account_tx");
            var result = response.Result;
            if (result.Text("account") != account || result.Require("validated", JsonValueKind.True).ValueKind != JsonValueKind.True ||
                result.Number("ledger_index_min") != first || result.Number("ledger_index_max") != last)
                throw new FormatException("XRPL account_tx returned unvalidated evidence or a different scope.");
            if (result.TryGetProperty("complete_ledgers", out _) &&
                XrplHistorySource.AdvertisedGaps(new SequenceInterval(first, last), result.Text("complete_ledgers")).Any())
                throw new InvalidDataException("XRPL account_tx reported a gap within the pinned interval.");
            foreach (var row in result.Require("transactions", JsonValueKind.Array).EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var index = row.ValidatedLedger();
                if (!hashes.TryGetValue(index, out var hash) || row.Hash("ledger_hash") != hash)
                    throw new FormatException("An XRPL account_tx row conflicts with the pinned ledger chain.");
                var id = row.Hash("hash");
                if (records.Count == MaxTransactions || !records.TryAdd(id, new(index, id)))
                    throw new InvalidDataException("XRPL account_tx exceeded the transaction budget or repeated an ID.");
            }
            marker = markers.Next(result);
            if (marker is null)
                return records.Values.ToArray();
        }
        throw new InvalidDataException($"XRPL account_tx exceeded {MaxAccountPages} pages.");
    }

    private sealed class RecordedTransport(IXrplTransport source, Action<string, string> record) : IXrplTransport
    {
        public void Record(string label, string raw) => record(label, raw);

        public async Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken)
        {
            var raw = await source.SendAsync(request, cancellationToken);
            Record(request["method"]!.GetValue<string>(), raw);
            return raw;
        }
    }
}
