using Xunit;

namespace Avklare.Recon.Core.Tests;

public sealed class ReconciliationTests
{
    private static readonly SourceNetworkId Network = new("xrpl", "offline");
    private static readonly AccountId Account = new(Network, "account");
    private static readonly AccountAsset Native = new(Account, AssetId.Native(Network, "XRP"));
    private static readonly SequenceInterval Interval = new(101, 103);
    private static readonly ReconciliationScope Scope = new(Native, Interval);

    private static ExactQuantity Drops(int value) => ExactQuantity.FromScaledInteger(value, 6);
    private static EvidenceId Evidence(string value) => new(Network, value);
    private static RecordSetVerificationBasis ManifestBasis() => new(Scope, Evidence("independent-manifest"));

    private static CoverageEvidence Coverage(
        VerificationStatus source = VerificationStatus.Verified,
        VerificationStatus durable = VerificationStatus.Verified,
        bool exhausted = true,
        params SequenceInterval[] gaps) =>
        new(Scope, Evidence("coverage-packet"), Interval, exhausted, source, durable, gaps,
            source == VerificationStatus.Verified ? ManifestBasis() : null);

    private static BalanceObservation Balance(long sequence, int drops) =>
        new(Native, sequence, Drops(drops), Evidence($"state-{sequence}"));

    [Fact]
    public void OffsettingOmissionsKeepCoverageIncompleteWhileBalanceAgrees()
    {
        (SourceRecord Record, Movement Movement)[] manifest =
        [
            (new(Evidence("credit"), 101), new(new(Evidence("credit"), Native, "principal"), Drops(7))),
            (new(Evidence("debit"), 102), new(new(Evidence("debit"), Native, "principal"), Drops(-7)))
        ];
        var captured = Array.Empty<SourceRecord>();
        Assert.Equal(Drops(0), manifest[0].Movement.Quantity + manifest[1].Movement.Quantity);
        Assert.Equal(2, manifest.Select(entry => entry.Record.Id).Except(captured.Select(record => record.Id)).Count());

        // The fixture manifest establishes omissions independently of the closing balance.
        var coverage = Coverage(VerificationStatus.Failed, VerificationStatus.Failed, true, new SequenceInterval(102, 102));
        var result = Reconciliation.Calculate(new(Scope, captured, [], coverage), Balance(100, 100), Balance(103, 100));

        Assert.Equal(CoverageStatus.Incomplete, result.Coverage.Status);
        Assert.Equal(CoverageReason.KnownHistoryGap | CoverageReason.SourceRecordsMissing |
            CoverageReason.DurableCaptureIncomplete, result.Coverage.Reasons);
        Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
        Assert.Equal(Drops(0), result.Balance.Difference);
    }

    [Theory]
    [InlineData(99, 114, 1, BalanceStatus.Disagree, BalanceReason.ClosingDifference)]
    [InlineData(100, 115, 0, BalanceStatus.Agree, BalanceReason.None)]
    public void CompleteHistoryIsIndependentOfOpeningBalance(int opening, int calculated, int difference,
        BalanceStatus status, BalanceReason reason)
    {
        var credit = Evidence("credit");
        var debit = Evidence("debit");
        var history = new CapturedHistory(Scope, [new(debit, 103), new(credit, 101)],
            [new(new(debit, Native, "principal"), Drops(-5)), new(new(credit, Native, "principal"), Drops(20))], Coverage());

        var result = Reconciliation.Calculate(history, Balance(100, opening), Balance(103, 115));

        Assert.Equal(CoverageStatus.Complete, result.Coverage.Status);
        Assert.Equal(Scope, result.Coverage.Scope);
        Assert.Equal(Scope, result.Balance.Scope);
        Assert.Equal(Drops(15), result.Balance.CapturedMovementTotal);
        Assert.Equal(Drops(calculated), result.Balance.CalculatedClosing);
        Assert.Equal(Drops(difference), result.Balance.Difference);
        Assert.Equal(status, result.Balance.Status);
        Assert.Equal(reason, result.Balance.Reasons);
    }

    [Theory]
    [InlineData(false, true, BalanceReason.MissingOpening)]
    [InlineData(true, false, BalanceReason.MissingClosing)]
    [InlineData(false, false, BalanceReason.MissingOpening | BalanceReason.MissingClosing)]
    public void MissingObservationsKeepAgreementUnknown(bool hasOpening, bool hasClosing, BalanceReason reason)
    {
        var result = Reconciliation.Calculate(new(Scope, [], [], Coverage()),
            hasOpening ? Balance(100, 100) : null, hasClosing ? Balance(103, 100) : null);

        Assert.Equal(CoverageStatus.Complete, result.Coverage.Status);
        Assert.Equal(BalanceStatus.Unknown, result.Balance.Status);
        Assert.Equal(reason, result.Balance.Reasons);
        Assert.Null(result.Balance.Difference);
        Assert.Equal(hasOpening ? Drops(100) : (ExactQuantity?)null, result.Balance.CalculatedClosing);
    }

    [Fact]
    public void EmptyIntervalCanAgreeWithOrWithoutCoverageEvidence()
    {
        var opening = Balance(100, 100);
        var closing = Balance(103, 100);
        var absent = Reconciliation.Calculate(new(Scope, [], []), opening, closing);
        var verified = Reconciliation.Calculate(new(Scope, [], [], Coverage()), opening, closing);

        Assert.Equal(CoverageStatus.Unknown, absent.Coverage.Status);
        Assert.Equal(CoverageReason.MissingEvidence, absent.Coverage.Reasons);
        Assert.Equal(CoverageStatus.Complete, verified.Coverage.Status);
        Assert.Equal(BalanceStatus.Agree, absent.Balance.Status);
        Assert.Equal(absent.Balance, verified.Balance);
    }

    [Theory]
    [InlineData(VerificationStatus.Unknown, VerificationStatus.Verified, true, CoverageStatus.Unknown, CoverageReason.SourceRecordSetUnverified)]
    [InlineData(VerificationStatus.Failed, VerificationStatus.Verified, true, CoverageStatus.Incomplete, CoverageReason.SourceRecordsMissing)]
    [InlineData(VerificationStatus.Verified, VerificationStatus.Unknown, true, CoverageStatus.Unknown, CoverageReason.DurableCaptureUnverified)]
    [InlineData(VerificationStatus.Verified, VerificationStatus.Failed, true, CoverageStatus.Incomplete, CoverageReason.DurableCaptureIncomplete)]
    [InlineData(VerificationStatus.Verified, VerificationStatus.Verified, false, CoverageStatus.Unknown, CoverageReason.PageExhaustionUnconfirmed)]
    public void AdvertisedRangeAloneCannotEstablishCompleteness(VerificationStatus source, VerificationStatus durable,
        bool exhausted, CoverageStatus status, CoverageReason reason)
    {
        var history = new CapturedHistory(Scope, [], [], Coverage(source, durable, exhausted));
        var result = Reconciliation.Calculate(history, Balance(100, 100), Balance(103, 100));

        Assert.Equal(status, result.Coverage.Status);
        Assert.Equal(reason, result.Coverage.Reasons);
        Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
    }

    [Theory]
    [InlineData(VerificationStatus.Verified)]
    [InlineData(VerificationStatus.Unknown)]
    public void ExhaustedPagesAndAdvertisedRangeWithoutIndependentBasisLeaveCoverageUnknown(VerificationStatus source)
    {
        var evidence = new CoverageEvidence(Scope, Evidence("coverage-packet"), Interval, true,
            source, VerificationStatus.Verified, []);
        var result = Reconciliation.Calculate(new(Scope, [], [], evidence), Balance(100, 100), Balance(103, 100));

        Assert.Equal(VerificationStatus.Unknown, evidence.SourceRecordSet);
        Assert.Equal(CoverageStatus.Unknown, result.Coverage.Status);
        Assert.Equal(CoverageReason.SourceRecordSetUnverified, result.Coverage.Reasons);
        Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
    }

    [Fact]
    public void IndependentManifestSupportsCompleteCoverageForTheSameScope()
    {
        var evidence = Coverage();
        var result = Reconciliation.Calculate(new(Scope, [], [], evidence), null, null);

        Assert.Equal(ManifestBasis(), evidence.RecordSetBasis);
        Assert.Equal(VerificationStatus.Verified, evidence.SourceRecordSet);
        Assert.Equal(CoverageStatus.Complete, result.Coverage.Status);
    }

    [Fact]
    public void RejectsRecordSetBasisFromTheCoveragePacketOrAnotherScope()
    {
        var packet = Evidence("coverage-packet");
        var otherScope = new ReconciliationScope(Native, new(101, 102));
        var wrongNetwork = new EvidenceId(new("xrpl", "other-network"), "manifest");

        foreach (var basis in new RecordSetVerificationBasis[]
        {
            new(Scope, packet),
            new(otherScope, Evidence("independent-manifest")),
            new(Scope, wrongNetwork)
        })
        {
            Assert.Throws<ArgumentException>("recordSetBasis", () =>
                new CoverageEvidence(Scope, packet, Interval, true, VerificationStatus.Verified,
                    VerificationStatus.Verified, [], basis));
        }
    }

    [Theory]
    [InlineData(true, CoverageReason.AdvertisedIntervalDoesNotCoverRequest)]
    [InlineData(false, CoverageReason.MissingAdvertisedInterval)]
    public void ClippedOrMissingAdvertisementKeepsCoverageUnknown(bool advertised, CoverageReason reason)
    {
        var evidence = new CoverageEvidence(Scope, Evidence("coverage-packet"), advertised ? new(101, 102) : null,
            true, VerificationStatus.Verified, VerificationStatus.Verified, [], ManifestBasis());
        var result = Reconciliation.Calculate(new(Scope, [], [], evidence), null, null);

        Assert.Equal(CoverageStatus.Unknown, result.Coverage.Status);
        Assert.Equal(reason, result.Coverage.Reasons);
    }

    [Fact]
    public void SameCurrencyWithDifferentIssuersRemainsSeparate()
    {
        var assetA = new AccountAsset(Account, AssetId.Issued(Network, "USD", "issuer-A"));
        var assetB = new AccountAsset(Account, AssetId.Issued(Network, "USD", "issuer-B"));
        var id = Evidence("transaction-with-two-assets");
        var record = new SourceRecord(id, 101);
        var credit = new Movement(new(id, assetA, "principal"), ExactQuantity.Parse("1.25"));
        var debit = new Movement(new(id, assetB, "principal"), ExactQuantity.Parse("-1.25"));

        var a = Reconciliation.Calculate(new(new(assetA, Interval), [record], [credit]),
            new(assetA, 100, default, Evidence("opening-A")), new(assetA, 103, credit.Quantity, Evidence("closing-A")));
        var b = Reconciliation.Calculate(new(new(assetB, Interval), [record], [debit]),
            new(assetB, 100, default, Evidence("opening-B")), new(assetB, 103, debit.Quantity, Evidence("closing-B")));

        Assert.NotEqual(assetA, assetB);
        Assert.NotEqual(assetA.Asset, AssetId.Native(Network, "USD"));
        Assert.NotEqual(credit.Id, debit.Id);
        Assert.Equal(BalanceStatus.Agree, a.Balance.Status);
        Assert.Equal(BalanceStatus.Agree, b.Balance.Status);
        Assert.Equal(ExactQuantity.Parse("1.25"), a.Balance.CapturedMovementTotal);
        Assert.Equal(ExactQuantity.Parse("-1.25"), b.Balance.CapturedMovementTotal);
        Assert.Throws<ArgumentException>(() => new CapturedHistory(new(assetA, Interval), [record], [credit, debit]));
    }

    [Fact]
    public void MultipleComponentsShareEvidenceWithoutColliding()
    {
        var id = Evidence("transaction");
        var record = new SourceRecord(id, 101);
        var principal = new Movement(new(id, Native, "principal"), Drops(-20));
        var fee = new Movement(new(id, Native, "fee"), Drops(-1));
        var otherAccount = new AccountAsset(new(Network, "other"), Native.Asset);
        SourceRecord[] records = [record];
        Movement[] movements = [principal, fee];
        var history = new CapturedHistory(Scope, records, movements);
        records[0] = new(Evidence("replacement"), 103);
        movements[0] = fee;

        Assert.Equal(record, Assert.Single(history.Records));
        Assert.Equal(new[] { principal, fee }, history.Movements);
        Assert.Equal(principal.Id, new MovementId(Evidence("transaction"), Native, "principal"));
        Assert.NotEqual(principal.Id, fee.Id);
        Assert.NotEqual(principal.Id, new MovementId(id, otherAccount, "principal"));
        Assert.Equal(Drops(-21), Reconciliation.Calculate(history, null, null).Balance.CapturedMovementTotal);
        Assert.Throws<ArgumentException>(() => new CapturedHistory(Scope, [record, new(id, 102)], [principal]));
        Assert.Throws<ArgumentException>(() => new CapturedHistory(Scope, [record], [principal, principal]));
        Assert.Throws<ArgumentException>(() => new CapturedHistory(Scope, [], [principal]));
    }

    [Fact]
    public void RetainsMismatchedBalancesForReviewAndRejectsMismatchedHistory()
    {
        var history = new CapturedHistory(Scope, [], []);
        var otherAccount = new AccountAsset(new(Network, "other"), Native.Asset);
        var otherAsset = new AccountAsset(Account, AssetId.Issued(Network, "XRP", "issuer"));

        var wrongOpening = new BalanceObservation(otherAccount, 101, Drops(100), Evidence("other-account"));
        var wrongClosing = new BalanceObservation(otherAsset, 104, Drops(100), Evidence("other-asset"));
        var balance = Reconciliation.Calculate(history, wrongOpening, wrongClosing).Balance;
        Assert.Equal(BalanceStatus.Unknown, balance.Status);
        Assert.Equal(BalanceReason.OpeningIdentityMismatch | BalanceReason.ClosingIdentityMismatch, balance.Reasons);
        Assert.Equal(wrongOpening, balance.Opening);
        Assert.Equal(wrongClosing, balance.ObservedClosing);
        Assert.Null(balance.CalculatedClosing);
        Assert.Null(balance.Difference);
        Assert.Throws<ArgumentException>(() => new CapturedHistory(Scope, [new(Evidence("outside"), 104)], []));
        Assert.Throws<ArgumentException>(() => new CapturedHistory(Scope,
            [new(new(new("xrpl", "different-network"), "transaction"), 101)], []));
        Assert.Throws<ArgumentException>(() => new CapturedHistory(new(otherAccount, Interval), [], [], Coverage()));
    }
}
