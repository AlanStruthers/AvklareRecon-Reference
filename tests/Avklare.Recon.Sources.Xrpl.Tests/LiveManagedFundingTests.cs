using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class LiveManagedFundingTests
{
    private const string Address = "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh";
    private const string Sender = "rPEPPER7kfTD9w2To4CQk6UCfuHM9c6GDY";
    private const string Parent = "A47DD97D9E18CEAF64155FAC0D8EC580E228B1061C3D20FA0534D145302DA662";
    private const string Anchor = "164E17D06C7BFA0864B2210B6CF1B600A00DC9EC0C8367084FF11F3026D2AB40";
    private static readonly string Transaction = new('C', 64);
    private const string Acknowledgement = "{\"account\":{\"classicAddress\":\"" + Address + "\",\"secret\":\"discard-me\"},\"hash\":\"" + Anchor + "\"}";

    [Theory]
    [InlineData(200, "Acknowledged")]
    [InlineData(202, "Acknowledged")]
    [InlineData(307, "Unknown")]
    [InlineData(429, "Unknown")]
    [InlineData(503, "Unknown")]
    public async Task FaucetSendsExactlyOneFixedAddressOnlyJsonRequest(int status, string outcome)
    {
        var requests = 0;
        var transport = new LiveManagedFunding(NoRead, (endpoint, bytes, limit, _) =>
        {
            requests++;
            Assert.Equal(OfflineManagedFunding.FaucetEndpoint, endpoint.AbsoluteUri);
            Assert.Equal(16384, limit);
            using var json = JsonDocument.Parse(bytes);
            Assert.Equal(new[] { "destination", "xrpAmount" }, json.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(Address, json.RootElement.GetProperty("destination").GetString());
            Assert.Equal("1.000001", json.RootElement.GetProperty("xrpAmount").GetString());
            return Task.FromResult(new ManagedHttpReply(status, true, System.Text.Encoding.UTF8.GetBytes(Acknowledgement), true));
        });
        var receipt = await transport.FundAsync(Address, "1000001", default);
        Assert.Equal(outcome, receipt.Outcome);
        Assert.Null(receipt.TransactionHash);
        Assert.DoesNotContain("discard-me", receipt.Evidence);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(false, true, Acknowledgement)]
    [InlineData(true, false, Acknowledgement)]
    [InlineData(true, true, "")]
    [InlineData(true, true, "{\"account\":{")]
    [InlineData(true, true, Acknowledgement + "{}")]
    [InlineData(true, true, "[]")]
    [InlineData(true, true, "{}")]
    [InlineData(true, true, "{\"account\":{\"classicAddress\":12}}")]
    [InlineData(true, true, "{\"account\":{\"classicAddress\":\"" + Sender + "\"}}")]
    [InlineData(true, true, "{\"account\":{\"classicAddress\":\"" + Address + "\",\"classicAddress\":\"" + Address + "\"}}")]
    [InlineData(true, true, "{\"error\":\"discard-me\",\"account\":{\"classicAddress\":\"" + Address + "\"}}")]
    public async Task UncertainSuccessResponseStaysUnknownWithoutRetry(bool json, bool complete, string body)
    {
        var requests = 0;
        var transport = new LiveManagedFunding(NoRead, (_, _, _, _) =>
        {
            requests++;
            return Task.FromResult(new ManagedHttpReply(200, json, System.Text.Encoding.UTF8.GetBytes(body), complete));
        });
        var receipt = await transport.FundAsync(Address, "1000001", default);
        Assert.Equal("Unknown", receipt.Outcome);
        Assert.Null(receipt.TransactionHash);
        Assert.DoesNotContain("discard-me", receipt.Evidence);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task InvalidUtf8OutsideTheAcknowledgementFieldsStaysUnknown()
    {
        var body = System.Text.Encoding.UTF8.GetBytes(Acknowledgement.Replace("discard-me", "~", StringComparison.Ordinal));
        body[Array.IndexOf(body, (byte)'~')] = 0xFF;
        var calls = 0;
        var transport = new LiveManagedFunding(NoRead, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult(new ManagedHttpReply(200, true, body, true));
        });
        var receipt = await transport.FundAsync(Address, "1", default);
        Assert.Equal("Unknown", receipt.Outcome);
        Assert.Null(receipt.TransactionHash);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AmbiguousTimeoutNeverRetriesAndC1FactoryCannotDispatch()
    {
        var tries = 0;
        var transport = new LiveManagedFunding(NoRead, (_, _, _, _) =>
        {
            tries++;
            throw new TaskCanceledException("provider content must not escape");
        });
        var receipt = await transport.FundAsync(Address, "1", default);
        Assert.Equal("Unknown", receipt.Outcome);
        Assert.Equal(1, tries);
        Assert.DoesNotContain("provider content", receipt.Evidence);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LiveManagedFunding.CreateReadOnly().FundAsync(Address, "1", default));
    }

    [Fact]
    public async Task HttpHandlerRejectsRedirectAndPayloadReplay()
    {
        var endpoint = new Uri(OfflineManagedFunding.FaucetEndpoint);
        using var handler = ManagedFundingHttp.CreateHandler(endpoint);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        using var content = new ManagedFundingHttp.SingleWriteContent("fixture"u8.ToArray());
        await content.CopyToAsync(Stream.Null);
        await Assert.ThrowsAsync<HttpRequestException>(() => content.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task PinChecksApprovedCheckpointAndCurrentHeadWithoutHistoricalBridge()
    {
        var rpc = new Fixture();
        var adapter = new LiveManagedFunding(rpc.Post, null);
        var pin = await adapter.PinAsync(LiveManagedFunding.Generation, Address, "1", default);
        Assert.Equal(80596, pin.Index);
        Assert.Equal(rpc.CurrentHash, pin.Hash);
        Assert.Equal(4, rpc.Calls);
        Assert.Contains("\"checkpointAncestryVerified\":false", pin.Evidence);
        rpc.FailCheckpoint = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.PinAsync(LiveManagedFunding.Generation, Address, "1", default));
        rpc.FailCheckpoint = false;
        rpc.NetworkId = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.PinAsync(LiveManagedFunding.Generation, Address, "1", default));
    }

    [Theory]
    [InlineData(false, "Observed")]
    [InlineData(true, "Attributable")]
    public async Task ObserverRequiresOperationalLineageAndKeepsExactDrops(bool hasHash, string outcome)
    {
        var rpc = new Fixture { Pages = 2 };
        var adapter = new LiveManagedFunding(rpc.Post, null);
        var result = await adapter.ObserveAsync(Address, new(LiveManagedFunding.Generation, 80595, Anchor),
            hasHash ? Transaction : null, default);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal("99999999999999999", result.DeliveredDrops);
        Assert.Equal("12", result.FeeDrops);
        Assert.Equal(Sender, result.Sender);
        Assert.Equal(2, rpc.PageCalls);
        Assert.DoesNotContain("discard-me", result.Evidence);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("partial")]
    [InlineData("delegate")]
    [InlineData("duplicate")]
    [InlineData("ambiguous")]
    [InlineData("pages")]
    [InlineData("oversize")]
    [InlineData("interval")]
    public async Task ObserverFailsClosedOnInvalidRequiredEvidence(string defect)
    {
        var rpc = new Fixture(defect);
        var adapter = new LiveManagedFunding(rpc.Post, null);
        var result = await adapter.ObserveAsync(Address, new(LiveManagedFunding.Generation, 80595, Anchor), Transaction, default);
        Assert.Equal("Unresolved", result.Outcome);
        Assert.Null(result.TransactionHash);
        Assert.InRange(rpc.PageCalls, 1, 8);
        Assert.InRange(rpc.Calls, 1, 24);
    }

    private static Task<ManagedHttpReply> NoRead(Uri _, byte[] __, int ___, CancellationToken ____) =>
        throw new InvalidOperationException("Unexpected read.");

    private sealed class Fixture(string defect = "")
    {
        public int Calls;
        public int PageCalls;
        public int Pages { get; init; } = 1;
        public int NetworkId = 1;
        public bool FailCheckpoint;
        private readonly string _operationalParent = defect == "broken" ? new string('D', 64) : Anchor;
        private const string Root = "0000000000000000000000000000000000000000000000000000000000000000";

        public string CurrentHash => HashHeader(80596, _operationalParent);

        public Task<ManagedHttpReply> Post(Uri endpoint, byte[] body, int limit, CancellationToken token)
        {
            Assert.Equal(XrplTestnetTransport.RippleEndpoint, endpoint.AbsoluteUri);
            Calls++;
            var request = JsonNode.Parse(body)!;
            var args = request["params"]![0]!;
            Assert.Equal(2, args["api_version"]!.GetValue<int>());
            var result = request["method"]!.GetValue<string>() switch
            {
                "server_info" => new JsonObject
                {
                    ["info"] = new JsonObject
                    {
                        ["network_id"] = NetworkId,
                        ["validated_ledger"] = new JsonObject { ["seq"] = 80596, ["hash"] = CurrentHash }
                    }
                },
                "ledger" => args["ledger_hash"]!.GetValue<string>() switch
                {
                    Parent => FailCheckpoint ? new JsonObject { ["error"] = "lgrNotFound" } : Header(80594, Parent,
                        "2860C933A2D32641CF25234C8425CDE5B213D3F6FF53152B7EF6B84375A5E536",
                        "4DAA8A0FE6044A6693A84A086B587592A68A79519B0B60318138952CCEF741BA",
                        "591924E1D013684E60931EDB95C37E087CEFB4DDABBA3DDA28EA591B206A8BB5",
                        "99999999710242706", 849237720, 849237721),
                    Anchor => Header(80595, Anchor, Parent,
                        "5977A0AC3AA80C13D73446FF63F2E049F51D66F0CEFC1ACA23563EAFD092E7A9",
                        "D067E3A1C152E45067E736FBBFC209639AE7324A2E5DE15A12353AAEAA423284",
                        "99999999710242670", 849237721, 849237722),
                    var hash when hash == CurrentHash => Header(80596, hash, _operationalParent, Root, Root,
                        "100", 849237722, 849237723),
                    _ => throw new InvalidOperationException("Unexpected ledger hash.")
                },
                "account_tx" => AccountTx(args),
                _ => throw new InvalidOperationException("Unexpected RPC method.")
            };
            result["status"] = result.ContainsKey("error") ? "error" : "success";
            var json = JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["result"] = result });
            return Task.FromResult(new ManagedHttpReply(200, true, json, !(defect == "oversize" && PageCalls > 0)));
        }

        private JsonObject AccountTx(JsonNode args)
        {
            PageCalls++;
            Assert.Equal(Address, args["account"]!.GetValue<string>());
            Assert.Equal(80596u, args["ledger_index_min"]!.GetValue<uint>());
            Assert.Equal(80596u, args["ledger_index_max"]!.GetValue<uint>());
            var tx = new JsonObject
            {
                ["TransactionType"] = "Payment", ["Destination"] = Address, ["Account"] = Sender,
                ["DeliverMax"] = "99999999999999999", ["Fee"] = "12", ["Flags"] = defect == "partial" ? 0x20000 : 0
            };
            if (defect == "delegate") tx["Delegate"] = Sender;
            var row = new JsonObject
            {
                ["validated"] = true, ["ledger_index"] = 80596, ["hash"] = Transaction, ["ledger_hash"] = CurrentHash,
                ["tx_json"] = tx, ["meta"] = new JsonObject()
                {
                    ["TransactionResult"] = "tesSUCCESS", ["delivered_amount"] = "99999999999999999",
                    ["untrusted"] = "discard-me"
                }
            };
            var rows = PageCalls == 1 && defect != "pages" ? new JsonArray(row) : new JsonArray();
            if (defect is "ambiguous" or "duplicate")
            {
                var additional = (JsonObject)row.DeepClone();
                if (defect == "ambiguous") additional["hash"] = new string('E', 64);
                rows.Add(additional);
            }
            var result = new JsonObject
            {
                ["account"] = Address, ["ledger_index_min"] = defect == "interval" ? 80597 : 80596, ["ledger_index_max"] = 80596,
                ["validated"] = true, ["transactions"] = rows
            };
            if (PageCalls < Pages || defect == "pages")
                result["marker"] = new JsonObject { ["ledger"] = 80596, ["seq"] = PageCalls };
            return result;
        }

        private static JsonObject Header(uint index, string hash, string parent, string tx, string account, string total, uint previous, uint time) =>
            new()
            {
                ["ledger_index"] = index, ["ledger_hash"] = hash, ["validated"] = true,
                ["ledger"] = new JsonObject
                {
                    ["closed"] = true, ["parent_hash"] = parent, ["transaction_hash"] = tx, ["account_hash"] = account,
                    ["total_coins"] = total, ["parent_close_time"] = previous, ["close_time"] = time,
                    ["close_time_resolution"] = 10, ["close_flags"] = 0
                }
            };

        private static string HashHeader(uint index, string parent)
        {
            Span<byte> bytes = stackalloc byte[122];
            bytes.Clear();
            "LWR\0"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], index);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], 100);
            Convert.FromHexString(parent).CopyTo(bytes[16..]);
            BinaryPrimitives.WriteUInt32BigEndian(bytes[112..], 849237722);
            BinaryPrimitives.WriteUInt32BigEndian(bytes[116..], 849237723);
            bytes[120] = 10;
            return Convert.ToHexString(SHA512.HashData(bytes)[..32]);
        }
    }
}
