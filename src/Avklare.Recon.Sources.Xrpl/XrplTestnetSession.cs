using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplTestnetIdentity(uint Head, string HeadHash, string AdvertisedLedgers, string RawJson)
{
    public const uint NetworkId = 1;
}

public sealed class XrplTestnetSession : ICapturePageSource, IBalanceObservationSource
{
    public const int MaxLedgers = 32;
    public static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(120);
    private readonly IXrplTransport _transport;
    private readonly Uri _endpoint;
    private readonly XrplLedgerSource _ledgers;
    private readonly XrplRpc _rpc;
    private readonly Dictionary<long, BalanceEvidence> _balances = [];
    private readonly Dictionary<long, XrplBalanceStatus> _statuses = [];
    private ReconciliationScope? _scope;

    public XrplTestnetSession(XrplTestnetTransport transport) : this(transport, transport.Endpoint) { }

    internal XrplTestnetSession(IXrplTransport transport, Uri endpoint)
    {
        _transport = transport;
        _endpoint = endpoint;
        _ledgers = new(transport);
        _rpc = new(transport);
    }

    public SourceNetworkId Network { get; } = new("xrpl", $"testnet-1-session-{Guid.NewGuid():N}");

    public async Task<XrplTestnetIdentity> ReadIdentityAsync(CancellationToken cancellationToken)
    {
        var response = await _rpc.ReadAsync("server_info", new(), cancellationToken);
        response.EnsureSuccess("server_info");
        var info = response.Result.Require("info", JsonValueKind.Object);
        if (!info.TryGetProperty("network_id", out _) || info.Number("network_id") != XrplTestnetIdentity.NetworkId)
            throw new FormatException("XRPL Testnet identity could not be established. Expected server_info network_id 1.");
        var head = info.Require("validated_ledger", JsonValueKind.Object);
        return new(XrplJson.LedgerIndex(head.Number("seq")), head.Hash("hash"), info.Text("complete_ledgers"), response.RawJson);
    }

    public async Task<XrplLedgerHeader> InspectAsync(uint? index, CancellationToken cancellationToken)
    {
        var identity = await ReadIdentityAsync(cancellationToken);
        var header = await _ledgers.ReadHeaderAsync(index ?? identity.Head, cancellationToken);
        ConfirmHead(identity, header);
        return header;
    }

    public (XrplLedgerHeader Opening, XrplLedgerHeader Closing)? Boundaries { get; private set; }
    public IReadOnlyDictionary<long, XrplBalanceStatus> BalanceStatuses => _statuses;

    public async IAsyncEnumerable<CapturePage> ReadPagesAsync(ReconciliationScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_scope is not null || scope.AccountAsset.Account.Network != Network)
            throw new InvalidOperationException("Use a fresh Testnet session for each capture.");
        _scope = scope;
        ValidateScope(scope.AccountAsset.Account.Value, scope.AccountAsset.Asset.Currency,
            scope.AccountAsset.Asset.Issuer, scope.Interval.First, scope.Interval.Last);

        var opening = XrplJson.LedgerIndex(scope.Interval.OpeningBoundary);
        var closing = XrplJson.LedgerIndex(scope.Interval.Last);
        var identity = await ReadIdentityAsync(cancellationToken);
        RequireAvailable(identity, opening, closing);
        var headers = new List<XrplLedgerHeader>();
        var hashes = new Dictionary<uint, string>();
        for (var seq = (long)opening; seq <= closing; seq++)
        {
            var header = await _ledgers.ReadHeaderAsync((uint)seq, cancellationToken);
            ConfirmHead(identity, header);
            var parent = ParentHash(header);
            if (headers.Count > 0 && parent != headers[^1].Hash)
                throw new FormatException("XRPL validated headers do not form a continuous parent-hash chain.");
            hashes.Add(header.Index, header.Hash);
            headers.Add(header);
        }
        Boundaries = (headers[0], headers[^1]);

        var history = new XrplHistorySource(_transport, hashes);
        CapturePage? final = null;
        var firstPage = true;
        await foreach (var page in history.ReadPagesAsync(scope, cancellationToken))
        {
            if (page.NextMarker is null)
                final = page;
            else if (firstPage)
                yield return page with { RawPayload = JsonSerializer.Serialize(new
                {
                    endpoint = _endpoint.AbsoluteUri, networkId = XrplTestnetIdentity.NetworkId, session = Network.Network,
                    before = identity.RawJson, headers = headers.Select(header => header.RawJson), response = page.RawPayload
                }) };
            else
                yield return page;
            firstPage = false;
        }
        if (final is null)
            throw new InvalidDataException("XRPL account history ended without a terminal page.");

        var balances = new XrplBalanceSource(_transport, hashes);
        foreach (var index in new[] { opening, closing })
        {
            var read = await balances.ReadAsync(scope.AccountAsset, index, cancellationToken);
            _statuses.Add(index, read.Status);
            _balances.Add(index, new BalanceEvidence(read.Observation, JsonSerializer.Serialize(new
            {
                endpoint = _endpoint.AbsoluteUri, ledger = index, ledgerHash = hashes[index],
                status = read.Status.ToString(), responses = read.RawResponses
            })));
        }

        var after = await ReadIdentityAsync(cancellationToken);
        RequireAvailable(after, opening, closing);
        var openingAfter = await _ledgers.ReadHeaderAsync(opening, cancellationToken);
        var closingAfter = await _ledgers.ReadHeaderAsync(closing, cancellationToken);
        ConfirmHead(after, openingAfter);
        ConfirmHead(after, closingAfter);
        if (openingAfter.Hash != hashes[opening] || closingAfter.Hash != hashes[closing] ||
            ParentHash(closingAfter) != hashes[closing - 1] || after.Head < identity.Head ||
            after.Head == identity.Head && after.HeadHash != identity.HeadHash)
            throw new FormatException("XRPL Testnet lineage changed during capture. Start a fresh capture.");

        yield return final with { RawPayload = JsonSerializer.Serialize(new
        {
            endpoint = _endpoint.AbsoluteUri, networkId = XrplTestnetIdentity.NetworkId, session = Network.Network,
            before = identity.RawJson, after = after.RawJson,
            headers = headers.Select(header => header.RawJson), openingAfter = openingAfter.RawJson,
            closingAfter = closingAfter.RawJson, response = final.RawPayload
        }) };
    }

    public async Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken = default) =>
        (await ReadEvidenceAsync(accountAsset, sequence, cancellationToken)).Observation;

    public Task<BalanceEvidence> ReadEvidenceAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_scope?.AccountAsset != accountAsset || !_balances.TryGetValue(sequence, out var evidence))
            throw new InvalidOperationException("Historical observation is outside the captured Testnet scope.");
        return Task.FromResult(evidence);
    }

    internal static void ConfirmHead(XrplTestnetIdentity identity, XrplLedgerHeader header)
    {
        if (header.Hash.Length != 64 || !header.Hash.All(Uri.IsHexDigit))
            throw new FormatException("XRPL header is missing a valid 256-bit ledger hash.");
        if (header.Index > identity.Head || header.Index == identity.Head && header.Hash != identity.HeadHash)
            throw new FormatException("XRPL validated header conflicts with the Testnet server_info head.");
    }

    internal static string ParentHash(XrplLedgerHeader header)
    {
        using var document = JsonDocument.Parse(header.RawJson);
        return document.RootElement.GetProperty("result").GetProperty("ledger").Hash("parent_hash");
    }

    internal static void RequireAvailable(XrplTestnetIdentity identity, uint opening, uint closing)
    {
        var requested = new SequenceInterval(opening, closing);
        if (closing > identity.Head || XrplHistorySource.AdvertisedGaps(requested, identity.AdvertisedLedgers).Any())
            throw new InvalidDataException($"XRPL endpoint does not advertise the entire interval including opening ledger {opening}. " +
                $"Validated head is {identity.Head}, complete_ledgers is {identity.AdvertisedLedgers}. Choose a retained interval.");
    }

    public static void ValidateScope(string account, string currency, string? issuer, long first, long last)
    {
        if (first < 2 || last < first || last > uint.MaxValue || last - first >= MaxLedgers)
            throw new ArgumentException($"Use an inclusive interval of 1 to {MaxLedgers} ledgers with first >= 2.");
        ValidateAddress(account);
        if (issuer is null && currency == "XRP")
            return;
        if (issuer is null || currency == "XRP" ||
            !(currency.Length == 3 && currency.All(character => char.IsAsciiLetterOrDigit(character) ||
                  "?!@#$%^&*<>(){}[]|".Contains(character)) ||
              currency.Length == 40 && currency.All(Uri.IsHexDigit) &&
              currency == currency.ToUpperInvariant() && currency[0..2] != "00"))
            throw new ArgumentException("Use XRP alone or an exact issued currency code and classic issuer address. Use uppercase 160-bit hex for RLUSD.");
        ValidateAddress(issuer);
    }

    private static void ValidateAddress(string address)
    {
        const string alphabet = "rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz";
        if (address.Length is < 25 or > 35 || address[0] != 'r')
            throw new ArgumentException("Expected a case-sensitive classic XRPL account address.");
        BigInteger value = 0;
        foreach (var character in address)
        {
            var digit = alphabet.IndexOf(character);
            if (digit < 0)
                throw new ArgumentException("Invalid classic XRPL account address alphabet.");
            value = value * 58 + digit;
        }
        var suffix = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var leadingZeros = address.TakeWhile(character => character == 'r').Count();
        if (leadingZeros + suffix.Length != 25)
            throw new ArgumentException("Invalid classic XRPL account address length.");
        var decoded = new byte[25];
        suffix.CopyTo(decoded, leadingZeros);
        var checksum = SHA256.HashData(SHA256.HashData(decoded.AsSpan(0, 21)));
        if (!decoded.AsSpan(21, 4).SequenceEqual(checksum.AsSpan(0, 4)))
            throw new ArgumentException("Invalid classic XRPL account address checksum.");
    }
}
