using System.Net;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed partial class TestnetTests
{
    private const string Account = "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa";
    private const string Issuer = "rQhWct2fv4Vc4KRjRgMrxa8xPN9Zx9iLKV";
    private const string Currency = "524C555344000000000000000000000000000000";
    private static readonly string Opening = new('A', 64);
    private static readonly string Closing = new('B', 64);

    [Fact]
    public async Task ValidatesIdentityAndPinnedHeaderUsingApiV2()
    {
        using var handler = new Handler((method, args, _) =>
        {
            if (method == "server_info")
                return Reply(Identity());
            Assert.Equal("ledger", method);
            Assert.Equal(102u, args["ledger_index"]!.GetValue<uint>());
            return Reply(Header(102, Closing, Opening));
        });
        using var client = new HttpClient(handler);
        var transport = new XrplTestnetTransport(client, XrplTestnetTransport.RippleEndpoint);
        var session = new XrplTestnetSession(transport);
        Assert.Equal(Closing, (await session.InspectAsync(null, default)).Hash);
        Assert.NotEqual(session.Network, new XrplTestnetSession(transport).Network);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("null")]
    public async Task FailsClosedOnWrongOrUnavailableNetwork(string network)
    {
        using var handler = new Handler((_, _, _) => Reply(Identity(network)));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<FormatException>(() => Session(client).InspectAsync(null, default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RejectsArbitraryEndpointsAndWriteMethods()
    {
        using var handler = new Handler((_, _, _) => throw new InvalidOperationException("Unexpected HTTP call."));
        using var client = new HttpClient(handler);
        Assert.Throws<ArgumentException>(() => new XrplTestnetTransport(client, "https://xrplcluster.com/"));
        var rpc = new XrplTestnetTransport(client, XrplTestnetTransport.RippleEndpoint);
        foreach (var request in new[]
        {
            """{"method":"submit","params":[{"api_version":2}]}""",
            """{"method":"ledger","params":[{"api_version":1}]}""",
            """{"method":"ledger","params":[{"api_version":2,"transactions":true}]}""",
            """{"method":"account_tx","params":[{"api_version":2,"ledger_index_min":-1,"ledger_index_max":-1}]}"""
        })
            await Assert.ThrowsAsync<ArgumentException>(() => rpc.SendAsync(JsonNode.Parse(request)!.AsObject(), default));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(302, 1)]
    [InlineData(400, 1)]
    [InlineData(429, 2)]
    [InlineData(503, 2)]
    public async Task RejectsRedirectsAndOnlyRetriesTransientHttpStatus(int status, int attempts)
    {
        using var handler = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Headers = { Location = new Uri("https://xrplcluster.com/") }
        }));
        using var client = new HttpClient(handler);
        var error = await Record.ExceptionAsync(() => Session(client).InspectAsync(null, default));
        if (status == 302)
            Assert.IsType<InvalidDataException>(error);
        else
            Assert.Equal((HttpStatusCode)status, Assert.IsType<HttpRequestException>(error).StatusCode);
        Assert.Equal(attempts, handler.Calls);
    }

    [Fact]
    public async Task RefusesRpcErrorsMalformedJsonAndOversizedResponses()
    {
        using var handler = new Handler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var session = Session(client);
        handler.Respond = (_, _, _) => Reply("""{"result":{"status":"error","error":"noPermission"}}""");
        Assert.Equal("noPermission", (await Assert.ThrowsAsync<XrplRpcException>(() => session.InspectAsync(null, default))).Code);
        handler.Respond = (_, _, _) => Reply("invalid JSON");
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => session.InspectAsync(null, default));
        handler.Respond = (_, _, _) => Reply(new string('a', XrplTestnetTransport.MaxResponseBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.InspectAsync(null, default));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellationAndRequestTimeoutHaveSeparateBehavior()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new Handler((_, _, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        });
        using var client = new HttpClient(handler);
        var session = Session(client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.InspectAsync(null, cancellation.Token));
        Assert.Equal(1, handler.Calls);
        handler.Respond = (_, _, token) => Task.FromCanceled<HttpResponseMessage>(new CancellationToken(true));
        await Assert.ThrowsAsync<TimeoutException>(() => session.InspectAsync(null, default));
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-account")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-ledger")]
    [InlineData("changed-boundary")]
    [InlineData("history-gap")]
    [InlineData("marker-cycle")]
    [InlineData("page-limit")]
    [InlineData("multipage")]
    public async Task EnforcesLiveEvidenceBoundaries(string scenario)
    {
        var headers = 0;
        var pages = 0;
        using var handler = new Handler((method, args, _) =>
        {
            switch (method)
            {
                case "server_info":
                    return Reply(scenario == "history-gap" ? Identity().Replace("1-102", "102") : Identity());
                case "ledger":
                    headers++;
                    return Reply(args["ledger_index"]!.GetValue<uint>() == 101
                        ? Header(101, scenario == "changed-boundary" && headers > 2 ? new string('C', 64) : Opening, Closing)
                        : Header(102, Closing, Opening));
                case "account_tx":
                    Assert.Equal(Account, args["account"]!.GetValue<string>());
                    Assert.Equal(102u, args["ledger_index_min"]!.GetValue<uint>());
                    Assert.Equal(102u, args["ledger_index_max"]!.GetValue<uint>());
                    Assert.True(args["forward"]!.GetValue<bool>());
                    if (pages > 0)
                        Assert.Equal(scenario == "marker-cycle" ? 1 : pages, args["marker"]!["seq"]!.GetValue<int>());
                    pages++;
                    var marker = scenario is "marker-cycle" or "page-limit" || scenario == "multipage" && pages < 3
                        ? $$""","marker":{"seq":{{(scenario == "marker-cycle" ? 1 : pages)}}}""" : "";
                    return Reply($$"""{"result":{"status":"success","validated":true,"account":"{{Account}}","ledger_index_min":102,"ledger_index_max":102,"transactions":[]{{marker}} } }""");
                case "account_lines":
                    Assert.Equal(Account, args["account"]!.GetValue<string>());
                    Assert.Equal(Issuer, args["peer"]!.GetValue<string>());
                    Assert.Null(args["ledger_index"]);
                    var hash = args["ledger_hash"]!.GetValue<string>();
                    if (scenario == "missing")
                        return Reply("""{"result":{"status":"error","error":"lgrNotFound"}}""");
                    return Reply($$"""
                        {"result":{"status":"success","validated":true,"ledger_index":{{(hash == Opening ? 101 : 102)}},
                        "ledger_hash":"{{(scenario == "wrong-ledger" ? Closing : hash)}}",
                        "account":"{{(scenario == "wrong-account" ? Issuer : Account)}}",
                        "lines":[{"account":"{{(scenario == "wrong-issuer" ? Account : Issuer)}}","currency":"{{Currency}}","balance":"1"}] } }
                        """);
                default:
                    throw new InvalidOperationException(method);
            }
        });
        using var client = new HttpClient(handler);
        var session = Session(client);
        var asset = new AccountAsset(new AccountId(session.Network, Account), AssetId.Issued(session.Network, Currency, Issuer));
        var scope = new ReconciliationScope(asset, new SequenceInterval(102, 102));
        async Task ReadAsync()
        {
            await foreach (var page in session.ReadPagesAsync(scope))
                if (page.NextMarker is null)
                    Assert.Contains(Closing, page.RawPayload);
        }
        if (scenario is "missing" or "multipage")
        {
            await ReadAsync();
            var observation = await session.GetAsync(asset, 101);
            if (scenario == "missing")
            {
                Assert.Null(observation);
                Assert.Equal(XrplBalanceStatus.HistoricalStateUnavailable, session.BalanceStatuses[101]);
            }
            else
            {
                Assert.Equal(ExactQuantity.Parse("1"), observation!.Quantity);
                Assert.Equal(3, pages);
            }
        }
        else if (scenario is "history-gap" or "page-limit")
            await Assert.ThrowsAsync<InvalidDataException>(ReadAsync);
        else
            await Assert.ThrowsAsync<FormatException>(ReadAsync);
        if (scenario == "page-limit")
            Assert.Equal(16, pages);
    }

    [Fact]
    public void ScopeRequiresExactAssetIdentityAndChecksummedAddresses()
    {
        XrplTestnetSession.ValidateScope(Account, Currency, Issuer, 102, 102);
        Assert.Throws<ArgumentException>(() => XrplTestnetSession.ValidateScope(Account.ToUpperInvariant(), "XRP", null, 102, 102));
        Assert.Throws<ArgumentException>(() => XrplTestnetSession.ValidateScope(Account, "XRP", null, 102, 134));
        Assert.Throws<ArgumentException>(() => XrplTestnetSession.ValidateScope(Account, "RLUSD", Issuer, 102, 102));
        Assert.Throws<ArgumentException>(() => XrplTestnetSession.ValidateScope(Account, "XRP", Issuer, 102, 102));
    }

    private static XrplTestnetSession Session(HttpClient client) =>
        new(new XrplTestnetTransport(client, XrplTestnetTransport.RippleEndpoint));

    private static string Identity(string network = "1") => $$"""
        {"result":{"status":"success","info":{"network_id":{{network}},"complete_ledgers":"1-102",
        "validated_ledger":{"seq":102,"hash":"{{Closing}}"} } } }
        """;

    private static string Header(uint index, string hash, string parent) => $$"""
        {"result":{"status":"success","validated":true,"ledger_index":{{index}},"ledger_hash":"{{hash}}",
        "ledger":{"ledger_index":{{index}},"ledger_hash":"{{hash}}","parent_hash":"{{parent}}",
        "closed":true,"close_time":1,"close_time_resolution":10} } }
        """;

    private static Task<HttpResponseMessage> Reply(string json) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });

    private sealed class Handler(Func<string, JsonObject, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Func<string, JsonObject, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(XrplTestnetTransport.RippleEndpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!;
            var args = Assert.Single(body["params"]!.AsArray())!.AsObject();
            Assert.Equal(2, args["api_version"]!.GetValue<int>());
            return await Respond(body["method"]!.GetValue<string>(), args, cancellationToken);
        }
    }
}
