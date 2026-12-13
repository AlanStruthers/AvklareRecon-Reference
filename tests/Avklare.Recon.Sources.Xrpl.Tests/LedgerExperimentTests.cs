using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed partial class TestnetTests
{
    private const uint FixtureLedger = 22581178;
    private const string FixtureRoot = "042AD8363F75CB776D63C8A1F921E7D61A22E3B7B464BB97183E5E0000114AF7";
    private const string ZeroHash = "0000000000000000000000000000000000000000000000000000000000000000";

    [Theory]
    [InlineData("authentic")]
    [InlineData("omitted")]
    [InlineData("duplicate")]
    [InlineData("transaction")]
    [InlineData("metadata")]
    [InlineData("missing-metadata")]
    [InlineData("wrong-root")]
    [InlineData("wrong-sequence")]
    [InlineData("wrong-hash")]
    [InlineData("wrong-parent")]
    [InlineData("corrupt-binary-header")]
    [InlineData("unavailable")]
    [InlineData("reset")]
    [InlineData("budget")]
    public async Task ExperimentChecksPinnedTreeAndFailsClosed(string scenario)
    {
        var fixture = FixtureJson("ledger-22581178-header.json");
        var header = fixture["result"]!["ledger"]!;
        var actualHash = header["ledger_hash"]!.GetValue<string>();
        var parent = header["parent_hash"]!.GetValue<string>();
        Assert.Equal(FixtureRoot, header["transaction_hash"]!.GetValue<string>());
        var binary = FixtureJson("ledger-22581178-binary.json");
        var result = binary["result"]!;
        var rows = result["ledger"]!["transactions"]!.AsArray();
        var selectedId = rows[0]!["hash"]!.GetValue<string>();
        var extraId = new string('F', 64);
        switch (scenario)
        {
            case "omitted": rows.RemoveAt(0); break;
            case "duplicate": rows.Add(rows[0]!.DeepClone()); break;
            case "transaction": rows[0]!["tx_blob"] = FlipHex(rows[0]!["tx_blob"]!.GetValue<string>()); break;
            case "metadata": rows[0]!["meta_blob"] = FlipHex(rows[0]!["meta_blob"]!.GetValue<string>()); break;
            case "missing-metadata": rows[0]!.AsObject().Remove("meta_blob"); break;
            case "wrong-root": header["transaction_hash"] = ZeroHash; break;
            case "wrong-sequence": result["ledger_index"] = FixtureLedger - 1; break;
            case "wrong-hash": result["ledger_hash"] = ZeroHash; break;
            case "wrong-parent": header["parent_hash"] = ZeroHash; break;
            case "corrupt-binary-header":
                result["ledger"]!["ledger_data"] = FlipHex(result["ledger"]!["ledger_data"]!.GetValue<string>());
                break;
            case "budget":
                rows.Clear();
                for (var i = 0; i <= XrplLedgerExperiment.MaxTransactions; i++)
                    rows.Add(new JsonObject());
                break;
        }

        var identityCalls = 0;
        using var handler = new Handler((method, args, _) =>
        {
            if (method == "server_info")
            {
                identityCalls++;
                var head = scenario == "reset" && identityCalls == 2 ? FixtureLedger - 1 : FixtureLedger;
                return Reply(ExperimentIdentity(head, actualHash));
            }
            if (method == "account_tx")
                return Reply(ExperimentIndex(FixtureLedger, actualHash, extraId));
            if (args["ledger_index"] is { } index)
                return Reply(index.GetValue<uint>() == FixtureLedger ? fixture.ToJsonString() :
                    ExperimentHeader(FixtureLedger - 1, parent, ZeroHash, ZeroHash));

            Assert.True(args["transactions"]!.GetValue<bool>());
            Assert.True(args["expand"]!.GetValue<bool>());
            Assert.True(args["binary"]!.GetValue<bool>());
            Assert.Equal(actualHash, args["ledger_hash"]!.GetValue<string>());
            return Reply(scenario == "unavailable" ? """{"result":{"status":"error","error":"lgrNotFound"}}""" : binary.ToJsonString());
        });
        using var client = new HttpClient(handler);
        var evidence = new List<string>();
        var verifier = new XrplLedgerExperiment(client, XrplTestnetTransport.RippleEndpoint, (_, raw) => evidence.Add(raw));
        var classificationCalls = 0;
        var run = () => verifier.RunAsync(Account, FixtureLedger, FixtureLedger, (_, blobs, _) =>
        {
            classificationCalls++;
            // The codec has separate binary and affected-account tests. Here the selected
            // ID models relevant account involvement even when there is no asset movement.
            return Task.FromResult(blobs.Select((_, i) => new XrplExperimentRelevance(i == 0, null)).ToArray());
        }, default);

        if (scenario == "authentic")
        {
            var comparison = await run();
            Assert.Equal(new XrplExperimentRecord(FixtureLedger, selectedId), Assert.Single(comparison.Missing));
            Assert.Equal(new XrplExperimentRecord(FixtureLedger, extraId), Assert.Single(comparison.Unexpected));
            Assert.Equal(FixtureRoot, Assert.Single(verifier.MatchedRoots).TransactionRoot);
            Assert.Equal(19, verifier.TransactionCount);
            Assert.Equal(8, verifier.RpcAttempts);
            Assert.Equal(8, evidence.Count);
            Assert.True(verifier.EnumerationComplete);
            Assert.True(verifier.BoundariesRechecked);
            Assert.Equal(1, classificationCalls);
            return;
        }

        var error = await Record.ExceptionAsync(run);
        if (scenario == "budget")
            Assert.IsType<InvalidDataException>(error);
        else if (scenario == "unavailable")
        {
            Assert.Equal("lgrNotFound", Assert.IsType<XrplRpcException>(error).Code);
            Assert.Contains("lgrNotFound", evidence[^1]);
        }
        else
            Assert.IsType<FormatException>(error);
        Assert.False(verifier.BoundariesRechecked);
        Assert.Equal(scenario == "reset" ? 1 : 0, classificationCalls);
    }

    [Fact]
    public async Task EmptyTreeMatchesProtocolZeroRootAndSkipsCodec()
    {
        const uint ledger = 102;
        var wire = new byte[4 + 118];
        "LWR\0"u8.CopyTo(wire);
        BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(4), ledger);
        Convert.FromHexString(Opening).CopyTo(wire, 16);
        var hash = Convert.ToHexString(SHA512.HashData(wire)[..32]);
        var binary = $$"""
            {"result":{"status":"success","validated":true,"ledger_index":102,"ledger_hash":"{{hash}}",
            "ledger":{"closed":true,"ledger_data":"{{Convert.ToHexString(wire.AsSpan(4))}}","transactions":[]} } }
            """;
        using var handler = new Handler((method, args, _) => Reply(method switch
        {
            "server_info" => ExperimentIdentity(ledger, hash),
            "account_tx" => ExperimentIndex(ledger, hash),
            "ledger" when args["ledger_hash"] is not null => binary,
            "ledger" when args["ledger_index"]!.GetValue<uint>() == ledger =>
                ExperimentHeader(ledger, hash, Opening, ZeroHash),
            _ => ExperimentHeader(101, Opening, ZeroHash, ZeroHash)
        }));
        using var client = new HttpClient(handler);
        var verifier = new XrplLedgerExperiment(client, XrplTestnetTransport.RippleEndpoint, (_, _) => { });

        var result = await verifier.RunAsync(Account, ledger, ledger, (_, _, _) => throw new InvalidOperationException(), default);

        Assert.Empty(result.Missing);
        Assert.Empty(result.Unexpected);
        Assert.Equal(ZeroHash, Assert.Single(verifier.MatchedRoots).TransactionRoot);
        Assert.True(verifier.BoundariesRechecked);
    }

    [Fact]
    public async Task BoundsAndCallerCancellationStopBeforeSendingRequests()
    {
        using var handler = new Handler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var verifier = new XrplLedgerExperiment(client, XrplTestnetTransport.RippleEndpoint, (_, _) => { });
        static Task<XrplExperimentRelevance[]> Classify(string account, IReadOnlyList<string> blobs, CancellationToken token) =>
            throw new InvalidOperationException();
        await Assert.ThrowsAsync<ArgumentException>(() => verifier.RunAsync(Account, 102, 134, Classify, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.RunAsync(Account, 102, 102, Classify, new CancellationToken(canceled: true)));
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, verifier.RpcAttempts);
    }

    [Fact]
    public async Task AggregateByteLimitStopsAcrossIndividuallyValidResponses()
    {
        using var handler = new Handler((method, args, _) =>
        {
            var raw = method == "server_info" ? ExperimentIdentity(110, Opening) :
                ExperimentHeader(args["ledger_index"]!.GetValue<uint>(), Opening, Opening, ZeroHash);
            return Reply(raw.PadRight(XrplTestnetTransport.MaxResponseBytes));
        });
        using var client = new HttpClient(handler);
        var recorded = 0;
        var verifier = new XrplLedgerExperiment(client, XrplTestnetTransport.RippleEndpoint, (_, _) => recorded++);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            verifier.RunAsync(Account, 102, 110, (_, _, _) => throw new InvalidOperationException(), default));

        Assert.Contains("aggregate", error.Message);
        Assert.Equal(8, recorded);
        Assert.Equal(9, verifier.RpcAttempts);
        Assert.Equal(XrplLedgerExperiment.MaxAggregateBytes + 1, verifier.ResponseBytes);
    }

    private static JsonObject FixtureJson(string filename) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", filename)))!.AsObject();

    private static string FlipHex(string hex) => hex[..^1] + (hex[^1] == '0' ? '1' : '0');

    private static string ExperimentIdentity(uint head, string hash) => $$"""
        {"result":{"status":"success","info":{"network_id":1,"complete_ledgers":"1-{{head}}",
        "validated_ledger":{"seq":{{head}},"hash":"{{hash}}"} } } }
        """;

    private static string ExperimentHeader(uint index, string hash, string parent, string root)
    {
        var json = JsonNode.Parse(Header(index, hash, parent))!;
        json["result"]!["ledger"]!["transaction_hash"] = root;
        return json.ToJsonString();
    }

    private static string ExperimentIndex(uint index, string hash, string? id = null)
    {
        var row = id is null ? "" : $$"""
            {"hash":"{{id}}","validated":true,"ledger_index":{{index}},"ledger_hash":"{{hash}}"}
            """;
        return $$"""
            {"result":{"status":"success","account":"{{Account}}","validated":true,
            "ledger_index_min":{{index}},"ledger_index_max":{{index}},"transactions":[{{row}}] } }
            """;
    }
}
