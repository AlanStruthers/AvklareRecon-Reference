using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avklare.Recon.Application;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record OfflineFundingLedger(long Index, string Hash, string? Parent, bool Validated);
public sealed record OfflineFundingCredit(string Hash, long LedgerIndex, string LedgerHash, bool Validated,
    string Type, string Result, string Destination, string Sender, string DeliveredDrops, string FeeDrops);
public sealed record OfflineFundingFixture(string Faucet, string Observer, string Generation, int NetworkId,
    string Destination, string RequestedDrops, string FaucetOutcome, string? AcknowledgedHash,
    int Calls, int Pages, OfflineFundingLedger[] Ledgers, OfflineFundingCredit[] Credits);

// The only transport shipped in Phase B. Endpoint fields are provenance labels in an offline fixture.
public sealed class OfflineManagedFunding : IManagedFundingTransport, IManagedFundingObserver
{
    public const string FaucetEndpoint = "https://faucet.altnet.rippletest.net/accounts";
    private readonly OfflineFundingFixture _fixture;
    private readonly FundingAnchor _anchor;

    public static OfflineManagedFunding Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 2 * 1024 * 1024) throw new InvalidDataException("Funding fixture size refused.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Funding fixture changed.");
        return new OfflineManagedFunding(JsonSerializer.Deserialize<OfflineFundingFixture>(bytes,
            new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Funding fixture required."));
    }

    public OfflineManagedFunding(OfflineFundingFixture fixture)
    {
        if (fixture.Faucet != FaucetEndpoint || fixture.Observer is not
            (XrplTestnetTransport.RippleEndpoint or XrplTestnetTransport.LabsEndpoint or XrplTestnetTransport.HoneyclusterEndpoint) ||
            fixture.NetworkId != 1 || string.IsNullOrEmpty(fixture.Generation) ||
            fixture.Calls is < 1 or > 24 || fixture.Pages is < 0 or > 8 || fixture.Pages > fixture.Calls ||
            fixture.Ledgers is not { Length: >= 1 and <= 24 } || fixture.Ledgers.Length > fixture.Calls ||
            fixture.Credits is not { Length: <= 512 } || (fixture.Credits.Length != 0 && fixture.Pages == 0) ||
            !Drops(fixture.RequestedDrops, positive: true) ||
            fixture.FaucetOutcome is not ("Acknowledged" or "Unknown") ||
            (fixture.AcknowledgedHash is not null && (fixture.FaucetOutcome != "Acknowledged" || !Hash(fixture.AcknowledgedHash))))
            throw new InvalidDataException("Funding fixture does not match the Testnet policy.");
        XrplTestnetSession.ValidateScope(fixture.Destination, "XRP", null, 2, 2);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        OfflineFundingLedger? previous = null;
        foreach (var ledger in fixture.Ledgers)
        {
            if (ledger is null || !ledger.Validated || ledger.Index is < 2 or > uint.MaxValue || !Hash(ledger.Hash) ||
                !hashes.Add(ledger.Hash) || (previous is not null && (ledger.Index != previous.Index + 1 || ledger.Parent != previous.Hash)))
                throw new InvalidDataException("Funding fixture lineage is uncertain.");
            previous = ledger;
        }
        _fixture = fixture with { Ledgers = [.. fixture.Ledgers], Credits = [.. fixture.Credits] };
        _anchor = new(fixture.Generation, fixture.Ledgers[0].Index, fixture.Ledgers[0].Hash);
    }

    public FundingAnchor Pin(string generation, string address, string amountDrops) =>
        generation == _anchor.Generation && address == _fixture.Destination && amountDrops == _fixture.RequestedDrops
            ? _anchor : throw new InvalidDataException("Funding fixture does not match this intent.");

    public bool MatchesGeneration(string generation) => generation == _anchor.Generation;

    public Task<FundingAnchor> PinAsync(string generation, string address, string amountDrops, CancellationToken token) =>
        Task.FromResult(Pin(generation, address, amountDrops));

    public Task<FundingReceipt> FundAsync(string address, string amountDrops, CancellationToken token) =>
        Task.FromResult(Fund(address, amountDrops));

    public Task<FundingObservation> ObserveAsync(string address, FundingAnchor anchor, string? acknowledgedHash, CancellationToken token) =>
        Task.FromResult(Observe(address, anchor, acknowledgedHash));

    public FundingReceipt Fund(string address, string amountDrops) =>
        address == _fixture.Destination && amountDrops == _fixture.RequestedDrops
            ? new(_fixture.FaucetOutcome, _fixture.AcknowledgedHash)
            : new("Unknown", null);

    public FundingObservation Observe(string address, FundingAnchor anchor, string? acknowledgedHash)
    {
        if (address != _fixture.Destination || anchor != _anchor) return new("Unresolved");
        var matching = new List<OfflineFundingCredit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credit in _fixture.Credits)
        {
            if (credit is null || !Hash(credit.Hash) || !seen.Add(credit.Hash) || !credit.Validated ||
                credit.LedgerIndex <= anchor.Index ||
                !_fixture.Ledgers.Any(l => l.Index == credit.LedgerIndex && l.Hash == credit.LedgerHash))
                return new("Unresolved");
            if (credit.Type != "Payment" || credit.Result != "tesSUCCESS" || credit.Destination != address ||
                credit.Sender == address || !Drops(credit.DeliveredDrops, positive: true) || !Drops(credit.FeeDrops))
                continue;
            XrplTestnetSession.ValidateScope(credit.Sender, "XRP", null, 2, 2);
            matching.Add(credit);
        }

        var attributed = matching.Find(c => c.Hash == acknowledgedHash);
        var observed = attributed ?? (matching.Count == 1 ? matching[0] : null);
        return observed is null ? new("Unresolved") : new(
            attributed is null ? "Observed" : "Attributable", observed.Hash, observed.LedgerHash, observed.LedgerIndex,
            observed.Destination, observed.Sender, observed.DeliveredDrops, observed.FeeDrops);
    }

    private static bool Hash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool Drops(string? value, bool positive = false) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var drops) &&
        drops >= (positive ? 1 : 0) && drops <= 100_000_000_000_000_000L &&
        value == drops.ToString(CultureInfo.InvariantCulture);
}
