using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplHistoryRead(
    CapturedHistory History,
    ImmutableArray<XrplTransaction> Transactions,
    ImmutableArray<string> RawPages);

public sealed class XrplHistorySource(IXrplTransport transport, IReadOnlyDictionary<uint, string>? ledgerHashes = null)
    : ICaptureEvidenceSource, ICapturePageSource
{
    private readonly XrplRpc _rpc = new(transport);

    public async Task<CapturedHistory> GetAsync(ReconciliationScope scope, CancellationToken cancellationToken = default) =>
        (await ReadAsync(scope, cancellationToken)).History;

    public async Task<XrplHistoryRead> ReadAsync(ReconciliationScope scope, CancellationToken cancellationToken = default)
    {
        var network = scope.AccountAsset.Account.Network;
        var first = scope.Interval.First;
        var last = scope.Interval.Last;
        var rows = new Dictionary<EvidenceId, (JsonElement Json, XrplTransaction Transaction)>();
        var rawPages = ImmutableArray.CreateBuilder<string>();
        var gaps = new List<SequenceInterval>();
        var advertisedFirst = first;
        var advertisedLast = last;
        await foreach (var page in FetchPagesAsync(scope, cancellationToken))
        {
            advertisedFirst = Math.Max(advertisedFirst, page.Bounds.First);
            advertisedLast = Math.Min(advertisedLast, page.Bounds.Last);
            gaps.AddRange(page.Gaps);
            for (var index = 0; index < page.Rows.Length; index++)
            {
                var row = page.Rows[index];
                var id = page.Ids[index];
                if (!page.Bounds.Contains(row.ValidatedLedger()))
                    throw new FormatException("XRPL account_tx returned a transaction outside the page bounds.");
                if (rows.TryGetValue(id, out var existing))
                {
                    if (!JsonElement.DeepEquals(existing.Json, row))
                        throw new FormatException($"Conflicting XRPL transaction evidence for '{id.Value}'.");
                    continue;
                }

                rows.Add(id, (row, XrplTransactionMapper.Map(network, row)));
            }
            rawPages.Add(page.RawPayload);
        }

        var transactions = rows.Values.Select(row => row.Transaction)
            .OrderBy(tx => tx.Record.Sequence).ThenBy(tx => tx.TransactionIndex)
            .ThenBy(tx => tx.Record.Id.Value, StringComparer.Ordinal).ToImmutableArray();
        var pages = rawPages.ToImmutable();
        var coverage = new CoverageEvidence(scope,
            XrplJson.Evidence(network, "account-tx", [scope.AccountAsset.Account.Value, $"{first}-{last}", .. pages]),
            advertisedFirst <= advertisedLast ? new SequenceInterval(advertisedFirst, advertisedLast) : null,
            pagesExhausted: true, VerificationStatus.Unknown, VerificationStatus.Unknown, MergeIntervals(gaps));
        var history = new CapturedHistory(scope, transactions.Select(tx => tx.Record),
            transactions.SelectMany(tx => tx.Movements).Where(movement => movement.Id.AccountAsset == scope.AccountAsset), coverage);
        return new(history, transactions, pages);
    }

    public async IAsyncEnumerable<CapturePage> ReadPagesAsync(ReconciliationScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var network = scope.AccountAsset.Account.Network;
        await foreach (var page in FetchPagesAsync(scope, cancellationToken))
        {
            yield return new CapturePage(page.RawPayload, page.RequestMarker, page.NextMarker, page.Bounds,
                page.Gaps, page.Ids, page.Rows.Select(row =>
                {
                    var mapped = Map(network, page.Bounds, row);
                    return new RecordPosting(mapped.Record, mapped.RawJson, mapped.Movements);
                }));
        }
    }

    private async IAsyncEnumerable<HistoryPage> FetchPagesAsync(ReconciliationScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        XrplJson.ValidateAsset(scope.AccountAsset.Asset);
        var network = scope.AccountAsset.Account.Network;
        var first = XrplJson.LedgerIndex(scope.Interval.First);
        var last = XrplJson.LedgerIndex(scope.Interval.Last);
        var markers = new XrplMarkers();
        JsonNode? marker = null;
        string? markerText = null;
        var pageCount = 0;

        do
        {
            if (ledgerHashes is not null && ++pageCount > 16)
                throw new InvalidDataException("XRPL account_tx exceeded 16 pages. Narrow the ledger interval.");
            var parameters = new JsonObject
            {
                ["account"] = scope.AccountAsset.Account.Value, ["ledger_index_min"] = first,
                ["ledger_index_max"] = last, ["forward"] = true, ["limit"] = 200
            };
            if (marker is not null)
                parameters["marker"] = marker;

            var page = await _rpc.ReadAsync("account_tx", parameters, cancellationToken);
            page.EnsureSuccess("account_tx");
            var result = page.Result;
            if (result.Text("account") != scope.AccountAsset.Account.Value ||
                !result.TryGetProperty("validated", out var validated) || validated.ValueKind != JsonValueKind.True)
                throw new FormatException("XRPL account_tx returned an unexpected account or unvalidated page.");

            var pageFirst = result.Number("ledger_index_min");
            var pageLast = result.Number("ledger_index_max");
            if (pageFirst < first || pageLast > last || pageFirst > pageLast)
                throw new FormatException("XRPL account_tx returned invalid bounds.");
            var gaps = result.TryGetProperty("complete_ledgers", out _)
                ? AdvertisedGaps(scope.Interval, result.Text("complete_ledgers")).ToArray() : [];
            var rows = result.Require("transactions", JsonValueKind.Array).EnumerateArray().ToArray();
            if (ledgerHashes is not null)
                foreach (var row in rows)
                    if (!ledgerHashes.TryGetValue(row.ValidatedLedger(), out var hash) || row.Hash("ledger_hash") != hash)
                        throw new FormatException("XRPL account_tx transaction does not match its pinned ledger hash.");
            var ids = rows.Select(row => new EvidenceId(network, row.Hash("hash"))).ToArray();
            var nextText = result.TryGetProperty("marker", out var next) ? next.GetRawText() : null;
            yield return new HistoryPage(page.RawJson, markerText, nextText,
                new SequenceInterval(pageFirst, pageLast), gaps, ids, rows);
            marker = markers.Next(result);
            markerText = nextText;
        }
        while (marker is not null);
    }

    private static XrplTransaction Map(SourceNetworkId network, SequenceInterval bounds, JsonElement row)
    {
        if (!bounds.Contains(row.ValidatedLedger()))
            throw new FormatException("XRPL account_tx returned a transaction outside the page bounds.");
        return XrplTransactionMapper.Map(network, row);
    }

    private sealed record HistoryPage(string RawPayload, string? RequestMarker, string? NextMarker,
        SequenceInterval Bounds, SequenceInterval[] Gaps, EvidenceId[] Ids, JsonElement[] Rows);

    internal static IEnumerable<SequenceInterval> AdvertisedGaps(SequenceInterval request, string advertisement)
    {
        var intervals = advertisement == "empty" ? [] : advertisement.Split(',').Select(ParseRange);
        var next = request.First;
        foreach (var interval in MergeIntervals(intervals))
        {
            if (interval.Last < next)
                continue;
            if (interval.First > request.Last)
                break;
            if (interval.First > next)
                yield return new SequenceInterval(next, interval.First - 1);
            next = interval.Last + 1;
            if (next > request.Last)
                yield break;
        }
        if (next <= request.Last)
            yield return new SequenceInterval(next, request.Last);
    }

    private static SequenceInterval ParseRange(string text)
    {
        var bounds = text.Split('-');
        if (bounds.Length > 2 ||
            !uint.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) || first == 0 ||
            !uint.TryParse(bounds[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var last) || last < first)
            throw new FormatException("Invalid XRPL complete_ledgers interval.");

        return new SequenceInterval(first, last);
    }

    private static IEnumerable<SequenceInterval> MergeIntervals(IEnumerable<SequenceInterval> ranges)
    {
        SequenceInterval? current = null;
        foreach (var range in ranges.OrderBy(range => range.First))
        {
            if (current is null)
                current = range;
            else if (range.First <= current.Last + 1)
                current = new SequenceInterval(current.First, Math.Max(current.Last, range.Last));
            else
            {
                yield return current;
                current = range;
            }
        }
        if (current is not null)
            yield return current;
    }
}
