using Avklare.Recon.Application;
using Avklare.Recon.Testing;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class OpeningReaderTests
{
    private static OpeningJob Job() => new(Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow.Date, OpeningFixture.Address, "fixture-generation", Guid.NewGuid(), "Running", 1, null, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));
    private static Task<OpeningResult> Read(OpeningFixture f) => new XrplOpeningReader(f.Endpoint).ReadAsync(Job(), (_, q, t) => f.SendAsync(q, t), CancellationToken.None);
    [Fact]
    public async Task ConsecutiveRoundedBoundaryExactDropsIssuedUnitsAndPinnedRechecks()
    {
        var f = new OpeningFixture(); var result = await Read(f);
        Assert.True(result.Complete); Assert.Equal(9u, result.Predecessor); Assert.Equal(10u, result.FirstIncluded);
        Assert.Equal("100000000000000001", result.Assets[0].Quantity); Assert.Equal("drops", result.Assets[0].Unit);
        Assert.Equal("0.0000000000000000000000000001", result.Assets[1].Quantity);
        Assert.Equal("EndpointAttested", result.Trust); Assert.Contains("Unknown", result.Lifecycle);
        Assert.Equal(2, f.IdentityReads); Assert.True(f.Transcript.Count < 32);
        Assert.Equal(2, f.Transcript.Count(x => System.Text.Encoding.UTF8.GetString(x.Request).Contains("ledger_hash") && System.Text.Encoding.UTF8.GetString(x.Request).Contains("\"method\":\"ledger\"")));
    }
    [Theory]
    [InlineData("MissingHistory", "HistoricalStateUnavailable")][InlineData("GappedHistory", "HistoricalStateUnavailable")]
    [InlineData("AccountAbsent", "AccountAbsent")][InlineData("UnboundAbsent", "HistoricalStateUnavailable")]
    [InlineData("Unavailable", "HistoricalStateUnavailable")][InlineData("Reset", "GenerationOrSessionChanged")]
    [InlineData("SameHeadConflict", "GenerationOrSessionChanged")][InlineData("AdvancedHeadReusesHash", "GenerationOrSessionChanged")]
    [InlineData("Liability", "UnsupportedInterpretation")][InlineData("AssetLimit", "UnsupportedAssetLimit")]
    [InlineData("NullMarker", "IncompletePagination")]
    [InlineData("Pagination", "IncompletePagination")]
    [InlineData("BadCurrency", "UnsupportedInterpretation")]
    public async Task DistinctNonAcceptableOutcomes(string mode, string outcome)
    {
        var result = await Read(new(mode)); Assert.False(result.Complete); Assert.Equal(outcome, result.Outcome);
    }
    [Theory]
    [InlineData("AdvancedHead")][InlineData("ChangedRange")][InlineData("ReformattedHeader")]
    public async Task StablePinnedBoundariesSurviveMovingHeadsAndAdvertisements(string mode)
    {
        var fixture = new OpeningFixture(mode);
        var result = await Read(fixture);
        Assert.True(result.Complete);
        Assert.Equal(9u, result.Predecessor);
        Assert.Equal(10u, result.FirstIncluded);
        Assert.Contains("ContinuityUnknown", result.Lifecycle);
        using var headRequest = System.Text.Json.JsonDocument.Parse(fixture.Transcript[1].Request);
        Assert.Equal(20, headRequest.RootElement.GetProperty("params")[0].GetProperty("ledger_index").GetInt32());
    }
    [Theory]
    [InlineData("InitialHeadConflict")][InlineData("FinalWrongNetwork")][InlineData("BrokenChain")][InlineData("WrongHash")][InlineData("WrongNetwork")][InlineData("Duplicate")][InlineData("Unicode")][InlineData("ChangedHeader")]
    public async Task ConflictingOrMalformedEvidenceFailsClosed(string mode) => await Assert.ThrowsAsync<FormatException>(() => Read(new(mode)));
    [Theory]
    [InlineData("0")][InlineData("1")][InlineData("18446744073709551615")]
    public async Task NativeIntegerDropsAreExact(string quantity)
    {
        var r = await Read(new() { Quantity = quantity }); Assert.Equal(quantity, r.Assets[0].Quantity);
    }
    [Theory]
    [InlineData("١")][InlineData("１")][InlineData("-1")][InlineData("1.0")][InlineData("18446744073709551616")]
    public async Task NativeUnsupportedQuantitiesFailClosed(string quantity) => await Assert.ThrowsAsync<FormatException>(() => Read(new() { Quantity = quantity }));
    [Fact]
    public async Task ExplicitZeroAndAbsentTrustLinesRetainDifferentEnumerationEvidence()
    {
        var zero = await Read(new() { Quantity = "0", Issued = "0" }); Assert.Equal("0", zero.Assets[1].Quantity);
        var absent = await Read(new("NoTrustLines")); Assert.True(absent.Complete); Assert.Single(absent.Assets); Assert.Equal("TrustLineAbsent", absent.TrustLineOutcome);
    }
    [Theory]
    [InlineData("1e-96")][InlineData("1E+2")][InlineData("+1.2500e-3")][InlineData("-1e-96")][InlineData("0e-256")][InlineData("1e-128")]
    public async Task IssuedExponentNotationIsCanonicalizedExactlyWithoutRounding(string value)
    {
        var result=await Read(new(){Issued=value});
        Assert.Equal(Avklare.Recon.Core.ExactQuantity.Parse(value).ToString(),result.Assets[1].Quantity);
        Assert.Equal(!value.StartsWith('-'),result.Complete);
    }
    [Theory]
    [InlineData("1e-129")][InlineData("1e257")][InlineData("1e129")]
    public async Task UnrepresentableIssuedQuantitiesHaveAnExplicitUnsupportedOutcome(string value)
    {
        var result=await Read(new(){Issued=value});Assert.False(result.Complete);Assert.Equal("UnsupportedInterpretation",result.Outcome);
    }
}
