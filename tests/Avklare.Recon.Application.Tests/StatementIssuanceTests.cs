using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Application.Tests;

public sealed class StatementIssuanceTests
{
    [Fact]
    public void StatementMetadataRequiresExplicitUtcBoundsAndVersionedInputs()
    {
        var network = new SourceNetworkId("fixture", "isolated");
        var scope = new ReconciliationScope(new AccountAsset(new AccountId(network, "account"),
            AssetId.Native(network, "UNIT")), new SequenceInterval(101, 103));
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var period = new StatementPeriod(start, start.AddDays(1), new EvidenceId(network, "first"), new EvidenceId(network, "last"));
        var rendering = new StatementRendering("Account", "AC", "UNIT", 1, 5);
        var request = new StatementRequest(Guid.NewGuid(), Guid.NewGuid(), scope, StatementClassification.Verified, period, rendering);
        StatementEligibility.Validate(request);

        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with { Period = period with { End = start } }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with
        {
            Period = period with { Start = start.ToOffset(TimeSpan.FromHours(1)) }
        }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with
        {
            Period = period with { EndEvidence = new EvidenceId(new SourceNetworkId("fixture", "another"), "last") }
        }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with { Rendering = rendering with { AccountCode = " " } }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with { Rendering = rendering with { Version = 2 } }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with { PredecessorId = Guid.NewGuid() }));
        Assert.Throws<ArgumentException>(() => StatementEligibility.Validate(request with { ReplacementReason = "No predecessor" }));
    }
}
