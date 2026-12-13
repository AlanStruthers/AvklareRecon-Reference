using Avklare.Recon.Sources.Xrpl;

using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class ManagedFundingTests
{
    private const string Destination = "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh";
    private const string Sender = "rPEPPER7kfTD9w2To4CQk6UCfuHM9c6GDY";
    private static readonly string AnchorHash = new('A', 64);
    private static readonly string LedgerHash = new('B', 64);
    private static readonly string TransactionHash = new('C', 64);

    private static OfflineFundingCredit Credit => new(TransactionHash, 101, LedgerHash, true, "Payment", "tesSUCCESS",
        Destination, Sender, "99999999999999999", "12");
    private static OfflineFundingFixture Fixture => new(OfflineManagedFunding.FaucetEndpoint,
        XrplTestnetTransport.RippleEndpoint, "fixture-generation", 1, Destination, "100",
        "Acknowledged", TransactionHash, 4, 1,
        [new(100, AnchorHash, null, true), new(101, LedgerHash, AnchorHash, true)], [Credit]);

    [Fact]
    public void ReceiptAndObservedCreditHaveDistinctEvidence()
    {
        var offline = new OfflineManagedFunding(Fixture);
        var anchor = offline.Pin(Fixture.Generation, Destination, "100");
        var receipt = offline.Fund(Destination, "100");
        var observed = offline.Observe(Destination, anchor, null);
        var attributed = offline.Observe(Destination, anchor, receipt.TransactionHash);
        Assert.Equal("Acknowledged", receipt.Outcome);
        Assert.Equal("Unknown", offline.Fund(Sender, "100").Outcome);
        Assert.Equal("Observed", observed.Outcome);
        Assert.Equal("Attributable", attributed.Outcome);
        Assert.Equal("99999999999999999", attributed.DeliveredDrops);
        Assert.Equal("12", attributed.FeeDrops);
        Assert.Equal(Sender, attributed.Sender);
    }

    [Fact]
    public void RejectsWrongNetworkResetGapAndBudgetExhaustion()
    {
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture with { NetworkId = 0 }));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture with { Faucet = "http://localhost/" }));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture with { Calls = 25 }));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture with { Calls = 24, Pages = 9 }));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture with
        {
            Ledgers = [Fixture.Ledgers[0], Fixture.Ledgers[1] with { Index = 103 }]
        }));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture).Pin("replacement", Destination, "100"));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture).Pin(Fixture.Generation, Sender, "100"));
        Assert.Throws<InvalidDataException>(() => new OfflineManagedFunding(Fixture).Pin(Fixture.Generation, Destination, "200"));
    }

    [Fact]
    public void UncertainOrMisdirectedCreditsCannotBeAttributed()
    {
        OfflineFundingCredit[][] cases =
        [
            [Credit, Credit],
            [Credit with { Destination = Sender }],
            [Credit with { Validated = false }],
            [Credit with { LedgerHash = AnchorHash }],
            [Credit with { Result = "tecUNFUNDED_PAYMENT" }],
            [Credit with { DeliveredDrops = "01" }],
            [Credit with { DeliveredDrops = "0.5" }]
        ];
        foreach (var credits in cases)
        {
            var offline = new OfflineManagedFunding(Fixture with { Credits = credits });
            Assert.Equal("Unresolved", offline.Observe(Destination, offline.Pin(Fixture.Generation, Destination, "100"), TransactionHash).Outcome);
        }
    }
}
