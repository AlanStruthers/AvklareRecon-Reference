using System.Text.Json.Nodes;
using Avklare.Recon.Core;
using Xunit;
using static Avklare.Recon.Sources.Xrpl.Tests.TransactionTests;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class HistoricalReadsTests
{
    private static readonly AccountId Account = new(Network, Sender);
    private static readonly AccountAsset Xrp = new(Account, Native);
    private static readonly AccountAsset Rlusd = new(Account, Token);
    private static readonly DateTimeOffset Epoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string PinnedHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public async Task ReadsValidatedLedgerHeaderAndConvertsRippleEpoch()
    {
        var raw = Fixture("rpc-ledger-validated").GetRawText();
        var rpc = new FakeTransport(raw, raw.Replace("\"validated\":true", "\"validated\":false"));
        var source = new XrplLedgerSource(rpc);
        var header = await source.ReadHeaderAsync();

        Assert.Equal(22232693u, header.Index);
        Assert.Equal(new DateTimeOffset(2026, 11, 11, 3, 52, 12, TimeSpan.Zero), header.CloseTime);
        Assert.Equal(10u, header.ResolutionSeconds);
        Assert.Equal(Fixture("rpc-ledger-validated").GetProperty("result").GetProperty("ledger_hash").GetString(), header.Hash);
        Assert.Equal(raw, header.RawJson);
        Assert.Equal("validated", rpc.Parameters(0).GetProperty("ledger_index").GetString());
        await Assert.ThrowsAsync<FormatException>(() => source.ReadHeaderAsync());
    }

    [Fact]
    public async Task HistoricalReserveRemainsSeparateFromBookedBalance()
    {
        var rawFees = Fixture("rpc-ledger-entry-feesettings").GetRawText();
        var rpc = new FakeTransport("""
            {"result":{"status":"success","ledger_index":22228558,"validated":true,
            "account_data":{"Account":"fixture-sender","Balance":"10000000","OwnerCount":1}}}
            """, rawFees);
        var balance = await new XrplBalanceSource(rpc).ReadAsync(Xrp, 22228558);
        var fees = await new XrplLedgerSource(rpc).ReadFeeSettingsAsync(22228558);

        Assert.Equal(XrplBalanceStatus.Observed, balance.Status);
        Assert.Equal(22228558, balance.Observation!.Sequence);
        Assert.Equal(1u, balance.OwnerCount);
        Assert.Equal(ExactQuantity.Parse("10"), balance.Observation.Quantity);
        Assert.Equal(ExactQuantity.Parse("1"), fees.ReserveBase);
        Assert.Equal(ExactQuantity.Parse("0.2"), fees.ReserveIncrement);
        Assert.Equal(10, fees.BaseFee.ToScaledInteger(6));
        Assert.Equal(ExactQuantity.Parse("1.2"), fees.ReserveFor(balance.OwnerCount!.Value));
        Assert.Equal(ExactQuantity.Parse("8.8"), balance.Observation.Quantity - fees.ReserveFor(1));
        Assert.Equal(22228558u, rpc.Parameters(0).GetProperty("ledger_index").GetUInt32());
        Assert.Equal(22228558u, rpc.Parameters(1).GetProperty("ledger_index").GetUInt32());
    }

    [Fact]
    public async Task LegacyReserveAndHexFeeRemainExact()
    {
        var raw = Fixture("rpc-ledger-entry-feesettings").GetRawText()
            .Replace("\"ReserveBaseDrops\":\"1000000\"", "\"ReserveBase\":20000000")
            .Replace("\"ReserveIncrementDrops\":\"200000\"", "\"ReserveIncrement\":5000000")
            .Replace("\"BaseFeeDrops\":\"10\"", "\"BaseFee\":\"A\"");
        var fee = await new XrplLedgerSource(new FakeTransport(raw)).ReadFeeSettingsAsync(22228558);

        Assert.Equal(ExactQuantity.Parse("25"), fee.ReserveFor(1));
        Assert.Equal(10, fee.BaseFee.ToScaledInteger(6));
    }

    [Fact]
    public async Task SequenceOnlyFixtureUsesItsHistoricalLedgerHeader()
    {
        const string absent = """{"result":{"status":"error","error":"actNotFound"}}""";
        var rpc = new FakeTransport(absent, Header(103, 100));
        var read = await new XrplBalanceSource(rpc).ReadAsync(Xrp, 103);

        Assert.Equal(XrplBalanceStatus.AccountAbsent, read.Status);
        Assert.Equal(default(ExactQuantity), read.Observation!.Quantity);
        Assert.Equal(2, read.RawResponses.Length);
        Assert.Equal(103u, rpc.Parameters(1).GetProperty("ledger_index").GetUInt32());

        var unavailable = new FakeTransport(absent, """{"result":{"status":"error","error":"lgrNotFound"}}""");
        var missing = await new XrplBalanceSource(unavailable).ReadAsync(Xrp, 103);
        Assert.Equal(XrplBalanceStatus.HistoricalStateUnavailable, missing.Status);
        Assert.Null(missing.Observation);
    }

    [Theory]
    [InlineData(null, null, null, null, "actNotFound")]
    [InlineData(103, true, null, Sender, "actNotFound")]
    [InlineData(103, true, "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", Sender, "actNotFound")]
    [InlineData(103, true, PinnedHash, null, "actNotFound")]
    [InlineData(103, true, PinnedHash, Receiver, "actNotFound")]
    [InlineData(102, true, PinnedHash, Sender, "actNotFound")]
    [InlineData(103, false, PinnedHash, Sender, "actNotFound")]
    [InlineData(null, null, null, null, "lgrNotFound")]
    public async Task PinnedReadPreservesUnavailableOrUnscopedAccountErrors(
        int? ledger, bool? validated, string? hash, string? account, string error)
    {
        var raw = BalanceError(error, ledger, validated, hash, account);
        var rpc = new FakeTransport(raw, Header(103, 100).Replace("hash-103", PinnedHash));
        var source = new XrplBalanceSource(rpc, new Dictionary<uint, string> { [103] = PinnedHash });

        var read = await source.ReadAsync(Xrp, 103);

        Assert.Equal(XrplBalanceStatus.HistoricalStateUnavailable, read.Status);
        Assert.Null(read.Observation);
        Assert.Equal(raw, Assert.Single(read.RawResponses));
        Assert.Single(rpc.Requests);
    }

    [Theory]
    [InlineData(true, "account_info")]
    [InlineData(false, "account_lines")]
    public async Task PinnedReadAcceptsExplicitAccountAbsence(bool isNative, string method)
    {
        var scope = isNative ? Xrp : Rlusd;
        var raw = BalanceError("actNotFound", 103, true, PinnedHash.ToLowerInvariant(), Sender);
        var rpc = new FakeTransport(raw);
        var source = new XrplBalanceSource(rpc, new Dictionary<uint, string> { [103] = PinnedHash });

        var read = await source.ReadAsync(scope, 103);

        Assert.Equal(XrplBalanceStatus.AccountAbsent, read.Status);
        Assert.Equal(scope, read.Observation!.AccountAsset);
        Assert.Equal(103, read.Observation.Sequence);
        Assert.Equal(default(ExactQuantity), read.Observation.Quantity);
        Assert.Equal(raw, Assert.Single(read.RawResponses));
        Assert.Equal(method, Assert.Single(rpc.Requests).GetProperty("method").GetString());
        Assert.Equal(Sender, rpc.Parameters(0).GetProperty("account").GetString());
        Assert.Equal(PinnedHash, rpc.Parameters(0).GetProperty("ledger_hash").GetString());
        Assert.False(rpc.Parameters(0).TryGetProperty("ledger_index", out _));
    }

    [Fact]
    public async Task LookupErrorAndWrongLedgerCannotBecomeZeroBalances()
    {
        var rpc = new FakeTransport("""{"result":{"status":"error","error":"internal"}}""",
            """{"result":{"status":"success","validated":true,"ledger_index":102}}""",
            """{"result":{"status":"error","error":"lgrNotFound"}}""");
        var source = new XrplBalanceSource(rpc);

        await Assert.ThrowsAsync<XrplRpcException>(() => source.ReadAsync(Xrp, 103));
        await Assert.ThrowsAsync<FormatException>(() => source.ReadAsync(Xrp, 103));
        var unavailable = await source.ReadAsync(Xrp, 103);
        Assert.Equal(XrplBalanceStatus.HistoricalStateUnavailable, unavailable.Status);
        Assert.Null(unavailable.Observation);
    }

    [Fact]
    public async Task TrustLineReadsExhaustPinnedPagesAndMatchCurrencyAndIssuer()
    {
        var rpc = new FakeTransport(Lines(Sender, "page2", Line("other-issuer", Currency, "99")),
            Lines(Sender, null, Line(Issuer, Currency, "1e-30"), Line(Issuer, "USD", "2")),
            Lines(Sender, null, Line("other-issuer", Currency, "99")));
        var source = new XrplBalanceSource(rpc);

        var observed = await source.ReadAsync(Rlusd, 103);
        Assert.Equal(XrplBalanceStatus.Observed, observed.Status);
        Assert.Equal(ExactQuantity.Parse("1e-30"), observed.Observation!.Quantity);
        Assert.Equal("page2", rpc.Parameters(1).GetProperty("marker").GetString());

        var absent = await source.ReadAsync(Rlusd, 103);
        Assert.Equal(XrplBalanceStatus.TrustLineAbsent, absent.Status);
        Assert.Equal(default(ExactQuantity), absent.Observation!.Quantity);
        Assert.All(rpc.Requests, request =>
        {
            var parameters = request.GetProperty("params")[0];
            Assert.Equal(103u, parameters.GetProperty("ledger_index").GetUInt32());
            Assert.Equal(Issuer, parameters.GetProperty("peer").GetString());
        });
    }

    [Fact]
    public async Task IssuerObservesOwnLiabilitiesSeparatelyFromClaimsOnPeers()
    {
        var rpc = new FakeTransport(Lines(Issuer, null, Line(Sender, Currency, "-5"),
            Line(Receiver, Currency, "-3"), Line("other", Currency, "100")));
        var scope = new AccountAsset(new(Network, Issuer), Token);
        var observed = await new XrplBalanceSource(rpc).ReadAsync(scope, 103);

        Assert.Equal(ExactQuantity.Parse("-8"), observed.Observation!.Quantity);
        Assert.False(rpc.Parameters(0).TryGetProperty("peer", out _));
    }

    [Fact]
    public async Task CutoffUsesStrictBoundaryAndIrregularCloseTimes()
    {
        var rpc = new FakeTransport(Header(104, 100), Header(100, 20), Header(102, 27), Header(103, 99));
        var cutoff = await new XrplLedgerSource(rpc).FindCutoffAsync(Epoch.AddSeconds(100), 100);

        Assert.NotNull(cutoff);
        Assert.Equal(103u, cutoff.LastBeforeEnd.Index);
        Assert.Equal(Epoch.AddSeconds(99), cutoff.LastBeforeEnd.CloseTime);
        Assert.Equal(104u, cutoff.FirstAtOrAfterEnd.Index);
        Assert.Equal(Epoch.AddSeconds(100), cutoff.FirstAtOrAfterEnd.CloseTime);
    }

    [Fact]
    public async Task InsufficientValidatedTipLeavesTheCutoffUnresolved()
    {
        var rpc = new FakeTransport(Header(103, 99));
        Assert.Null(await new XrplLedgerSource(rpc).FindCutoffAsync(Epoch.AddSeconds(100), 100));
        Assert.Single(rpc.Requests);
    }

    private static string BalanceError(string error, int? ledger, bool? validated, string? hash, string? account)
    {
        var result = new JsonObject { ["status"] = "error", ["error"] = error };
        if (ledger.HasValue)
            result["ledger_index"] = ledger.Value;
        if (validated.HasValue)
            result["validated"] = validated.Value;
        if (hash is not null)
            result["ledger_hash"] = hash;
        if (account is not null)
            result["account"] = account;
        return new JsonObject { ["result"] = result }.ToJsonString();
    }

    private static string Header(int ledger, int time) => new JsonObject
    {
        ["result"] = new JsonObject
        {
            ["status"] = "success", ["validated"] = true, ["ledger_index"] = ledger, ["ledger_hash"] = $"hash-{ledger}",
            ["ledger"] = new JsonObject { ["close_time"] = time, ["close_time_resolution"] = 10 }
        }
    }.ToJsonString();

    private static JsonObject Line(string peer, string currency, string balance) => new()
    {
        ["account"] = peer, ["currency"] = currency, ["balance"] = balance
    };

    private static string Lines(string account, string? marker, params JsonObject[] lines)
    {
        var result = new JsonObject
        {
            ["status"] = "success", ["validated"] = true, ["ledger_index"] = 103, ["account"] = account,
            ["lines"] = new JsonArray(lines)
        };
        if (marker is not null)
            result["marker"] = marker;
        return new JsonObject { ["result"] = result }.ToJsonString();
    }
}
