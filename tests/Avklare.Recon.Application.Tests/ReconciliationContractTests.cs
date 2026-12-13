using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Application.Tests;

public sealed class ReconciliationContractTests
{
    [Fact]
    public async Task OfflinePortsSupplyBoundedCaptureAndIndependentObservations()
    {
        var network = new SourceNetworkId("fixture", "offline");
        var accountAsset = new AccountAsset(new(network, "account"), AssetId.Native(network, "unit"));
        var scope = new ReconciliationScope(accountAsset, new(11, 12));
        var record = new SourceRecord(new(network, "movement-source"), 12);
        var movement = new Movement(new(record.Id, accountAsset, "principal"), ExactQuantity.Parse("5"));
        var history = new CapturedHistory(scope, [record], [movement]);
        var opening = new BalanceObservation(accountAsset, 10, ExactQuantity.Parse("20"), new(network, "opening-source"));
        var closing = new BalanceObservation(accountAsset, 12, ExactQuantity.Parse("25"), new(network, "closing-source"));
        ICaptureEvidenceSource captureSource = new FixtureCaptureSource(history);
        IBalanceObservationSource balanceSource = new FixtureBalanceSource(opening, closing);

        var capture = await captureSource.GetAsync(scope);
        var observedOpening = await balanceSource.GetAsync(accountAsset, scope.Interval.OpeningBoundary);
        var observedClosing = await balanceSource.GetAsync(accountAsset, scope.Interval.Last);
        var result = Reconciliation.Calculate(capture, observedOpening, observedClosing);

        Assert.Equal(CoverageStatus.Unknown, result.Coverage.Status);
        Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
        Assert.Equal(opening.Evidence, result.Balance.Opening?.Evidence);
        Assert.Equal(closing.Evidence, result.Balance.ObservedClosing?.Evidence);
        Assert.Null(await balanceSource.GetAsync(accountAsset, 11));
    }

    private sealed class FixtureCaptureSource(CapturedHistory history) : ICaptureEvidenceSource
    {
        public Task<CapturedHistory> GetAsync(ReconciliationScope scope, CancellationToken cancellationToken)
        {
            Assert.Equal(history.Scope, scope);
            return Task.FromResult(history);
        }
    }

    private sealed class FixtureBalanceSource(params BalanceObservation[] observations) : IBalanceObservationSource
    {
        public Task<BalanceObservation?> GetAsync(AccountAsset accountAsset, long sequence, CancellationToken cancellationToken) =>
            Task.FromResult(observations.SingleOrDefault(o => o.AccountAsset == accountAsset && o.Sequence == sequence));
    }
}
