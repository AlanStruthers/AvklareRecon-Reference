using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class HeaderTrustTests
{
    private static XrplHeaderObservation Sample(string endpoint) => new(endpoint, $"testnet-1-session-{Guid.NewGuid():N}", 1,
        [new(100, new('A', 64), new('C', 64), new('0', 64)), new(101, new('B', 64), new('A', 64), new('0', 64))]);

    [Theory]
    [InlineData("match", "corroborated")]
    [InlineData("unqualified", "uncorroborated")]
    [InlineData("shared-backend", "uncorroborated")]
    [InlineData("shared-operator", "uncorroborated")]
    [InlineData("wrong-network", "uncorroborated")]
    [InlineData("wrong-session", "uncorroborated")]
    [InlineData("same-session", "uncorroborated")]
    [InlineData("missing-opening", "uncorroborated")]
    [InlineData("wrong-parent", "uncorroborated")]
    [InlineData("reset", "uncorroborated")]
    public void RequiresQualifiedAgreementOnTheWholeRange(string scenario, string expected)
    {
        var a = Sample("fixture-a");
        var b = Sample("fixture-b");
        b = scenario switch
        {
            "wrong-network" => b with { NetworkId = 2 },
            "wrong-session" => b with { Session = "unknown" },
            "same-session" => b with { Session = a.Session },
            "missing-opening" => b with { Headers = [b.Headers[1]] },
            "wrong-parent" => b with { Headers = [b.Headers[0], b.Headers[1] with { ParentHash = new('Y', 64) }] },
            "reset" => b with { Headers = [b.Headers[0] with { Hash = new('D', 64) },
                b.Headers[1] with { ParentHash = new('D', 64) }] },
            _ => b
        };
        XrplOperatorQualification? Qualify(string endpoint) => scenario == "unqualified" ? null :
            new(scenario == "shared-operator" ? "operator" : endpoint,
                scenario == "shared-backend" ? "backend" : endpoint, "reviewed deterministic evidence");
        var decision = XrplHeaderTrust.Assess(101, 101, [a, b], Qualify);
        Assert.Equal(expected, decision.Trust);
        Assert.Equal(expected == "corroborated", decision.Failure is null);
        Assert.Equal("unknown", XrplHeaderTrust.Coverage(decision, unresolved: true, indexMismatch: false));
        Assert.Equal("incomplete", XrplHeaderTrust.Coverage(decision, unresolved: true, indexMismatch: true));
    }

    [Fact]
    public void ExposedPublicEndpointsNeverQualifyFromAttributionAlone()
    {
        var ripple = Sample(XrplTestnetTransport.RippleEndpoint);
        var honeycluster = Sample(XrplTestnetTransport.HoneyclusterEndpoint);
        Assert.Equal("attested", XrplHeaderTrust.Assess(101, 101, [ripple], XrplHeaderTrust.PublicQualification).Trust);
        Assert.Equal("uncorroborated", XrplHeaderTrust.Assess(101, 101, [ripple, honeycluster], XrplHeaderTrust.PublicQualification).Trust);
    }
}
