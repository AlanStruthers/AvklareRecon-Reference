using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;
using Xunit;
using static Avklare.Recon.Sources.Xrpl.Tests.TransactionTests;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class HistoryTests
{
    private static readonly ReconciliationScope Scope = new(new(new(Network, Receiver), Native), new(101, 103));

    [Fact]
    public async Task TraversalPinsBothBoundsAndRetainsOverlappingEvidenceOnce()
    {
        var first = Payment(101);
        var continuation = new JsonObject { ["ledger"] = 101, ["seq"] = 2 };
        var rpc = new FakeTransport(Page([first], marker: continuation), Page([first, Payment(103, "tx-2")]));
        var capture = await new XrplHistorySource(rpc).ReadAsync(Scope);

        Assert.Equal(2, rpc.Requests.Count);
        Assert.All(rpc.Requests, request =>
        {
            Assert.Equal("account_tx", request.GetProperty("method").GetString());
            var parameters = request.GetProperty("params")[0];
            Assert.Equal(2, parameters.GetProperty("api_version").GetInt32());
            Assert.Equal(Receiver, parameters.GetProperty("account").GetString());
            Assert.Equal(101, parameters.GetProperty("ledger_index_min").GetInt32());
            Assert.Equal(103, parameters.GetProperty("ledger_index_max").GetInt32());
            Assert.True(parameters.GetProperty("forward").GetBoolean());
        });
        Assert.False(rpc.Parameters(0).TryGetProperty("marker", out _));
        Assert.True(JsonElement.DeepEquals(Element(continuation), rpc.Parameters(1).GetProperty("marker")));
        Assert.Equal(new long[] { 101, 103 }, capture.History.Records.Select(record => record.Sequence));
        Assert.Equal(2, capture.History.Movements.Length);
        Assert.Equal(2, capture.RawPages.Length);
        Assert.Equal(first.ToJsonString(), capture.Transactions[0].RawJson);
        Assert.True(capture.History.Coverage!.PagesExhausted);
        Assert.Equal(VerificationStatus.Unknown, capture.History.Coverage.DurableCapture);
        Assert.Null(capture.History.Coverage.RecordSetBasis);
    }

    [Fact]
    public async Task OffsettingOmissionsCannotBeRuledOutByExhaustionAndMatchingBalances()
    {
        var zeroNetExpected = new[] { 7, -7 };
        Assert.Equal(0, zeroNetExpected.Sum());
        var rpc = new FakeTransport(Page([], advertised: "101-103"));
        var capture = await new XrplHistorySource(rpc).ReadAsync(Scope);
        var opening = new BalanceObservation(Scope.AccountAsset, 100, ExactQuantity.FromScaledInteger(100, 6), new(Network, "open"));
        var closing = new BalanceObservation(Scope.AccountAsset, 103, opening.Quantity, new(Network, "close"));
        var result = Reconciliation.Calculate(capture.History, opening, closing);

        Assert.Empty(capture.History.Records);
        Assert.Equal(Scope.Interval, capture.History.Coverage!.AdvertisedInterval);
        Assert.True(capture.History.Coverage.PagesExhausted);
        Assert.Equal(VerificationStatus.Unknown, capture.History.Coverage.SourceRecordSet);
        Assert.Equal(CoverageStatus.Unknown, result.Coverage.Status);
        Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
    }

    [Fact]
    public async Task ClippedPageBoundsAndDisjointAdvertisementAreRecorded()
    {
        var rpc = new FakeTransport(Page([], first: 102, advertised: "100-101,103-104"));
        var capture = await new XrplHistorySource(rpc).ReadAsync(Scope);
        var evidence = capture.History.Coverage!;

        Assert.Equal(new SequenceInterval(102, 103), evidence.AdvertisedInterval);
        Assert.Equal(new SequenceInterval(102, 102), Assert.Single(evidence.KnownGaps));
        Assert.Equal(CoverageStatus.Incomplete, Reconciliation.Calculate(capture.History, null, null).Coverage.Status);
    }

    [Fact]
    public async Task RejectsRepeatedOrCyclicMarkersEvenWhenObjectPropertiesAreReordered()
    {
        var first = JsonNode.Parse("""{"ledger":101,"seq":2}""");
        var same = JsonNode.Parse("""{"seq":2,"ledger":101}""");
        var rpc = new FakeTransport(Page([], marker: first), Page([], marker: JsonValue.Create("other")), Page([], marker: same));
        await Assert.ThrowsAsync<FormatException>(() => new XrplHistorySource(rpc).ReadAsync(Scope));
    }

    [Theory]
    [InlineData("""{"result":{"status":"success","validated":true,"account":"fixture-receiver","ledger_index_min":101,"ledger_index_max":103,"marker":null,"transactions":[]}}""")]
    [InlineData("""{"result":{"status":"success","validated":true,"account":"fixture-receiver","ledger_index_min":101,"ledger_index_max":103}}""")]
    [InlineData("""{"result":{"status":"success","validated":true,"account":"fixture-receiver","ledger_index_min":103,"ledger_index_max":101,"transactions":[]}}""")]
    [InlineData("""{"result":{"status":"success","validated":true,"account":"fixture-receiver","ledger_index_min":101,"ledger_index_max":103,"transactions":[],"complete_ledgers":"101-103,invalid"}}""")]
    [InlineData("""{"result":{"status":"success","account":"fixture-receiver","ledger_index_min":101,"ledger_index_max":103,"transactions":[]}}""")]
    public async Task RejectsMalformedContinuationOrPage(string badResponse)
    {
        var rpc = new FakeTransport(Page([], marker: JsonValue.Create("next")), badResponse);
        await Assert.ThrowsAsync<FormatException>(() => new XrplHistorySource(rpc).ReadAsync(Scope));
    }

    [Fact]
    public async Task FailedContinuationDoesNotReturnPartialCapture()
    {
        var rpc = new FakeTransport(Page([Payment(101)], marker: JsonValue.Create("next")),
            """{"result":{"status":"error","error":"lgrNotFound"}}""");
        var error = await Assert.ThrowsAsync<XrplRpcException>(() => new XrplHistorySource(rpc).ReadAsync(Scope));
        Assert.Equal("lgrNotFound", error.Code);
    }

    [Theory]
    [InlineData(104, true)]
    [InlineData(101, false)]
    public async Task RejectsTransactionsOutsideTheBoundOrUnvalidated(int ledger, bool validated)
    {
        var row = Payment(ledger);
        row["validated"] = validated;
        var rpc = new FakeTransport(Page([row]));
        await Assert.ThrowsAsync<FormatException>(() => new XrplHistorySource(rpc).ReadAsync(Scope));
    }

    [Fact]
    public async Task ConflictingReplayIsRejected()
    {
        var rpc = new FakeTransport(Page([Payment(101)], marker: JsonValue.Create("next")), Page([Payment(102)]));
        await Assert.ThrowsAsync<FormatException>(() => new XrplHistorySource(rpc).ReadAsync(Scope));
    }

    private static string Page(JsonObject[] transactions, int first = 101, JsonNode? marker = null, string? advertised = null)
    {
        var result = new JsonObject
        {
            ["status"] = "success", ["account"] = Receiver, ["ledger_index_min"] = first, ["ledger_index_max"] = 103,
            ["validated"] = true, ["transactions"] = new JsonArray(transactions.Select(row => row.DeepClone()).ToArray())
        };
        if (marker is not null)
            result["marker"] = marker.DeepClone();
        if (advertised is not null)
            result["complete_ledgers"] = advertised;
        return new JsonObject { ["result"] = result }.ToJsonString();
    }
}
