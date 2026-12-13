using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;

namespace Avklare.Recon.Testing;

// A deterministic byte transport, never an HTTP client. Shared by reader and guarded SQL tests.
public sealed class OpeningFixture(string mode = "Complete") : IOfflineOpeningTransport
{
    public const string Address = "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh";
    public const string Issuer = "rPT1Sjq2YGrBMTttX4GZHjKu9dyfzbpAYe";
    public string Endpoint => "offline://mission-017/fixture-v1";
    public List<(byte[] Request, byte[] Response)> Transcript { get; } = [];
    public int IdentityReads { get; private set; }
    public string Quantity { get; set; } = "100000000000000001";
    public string Issued { get; set; } = "0.0000000000000000000000000001";
    public DateTime Date { get; set; } = DateTime.UtcNow.Date;
    public Task<byte[]> SendAsync(byte[] request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode == "TransportFailure") throw new IOException("Offline failure.");
        var q = JsonNode.Parse(request)!; var method = q["method"]!.GetValue<string>(); var args = q["params"]![0]!;
        var result = new JsonObject { ["status"] = "success" };
        switch (method)
        {
            case "server_info":
                IdentityReads++;
                var final = IdentityReads > 1;
                var head = final && mode == "AdvancedHead" ? 21u : final && mode == "Reset" ? 2u : 20u;
                result["info"] = new JsonObject { ["network_id"] = mode == "WrongNetwork" || final && mode == "FinalWrongNetwork" ? 0 : 1,
                    ["complete_ledgers"] = mode == "MissingHistory" ? "10-20" : mode == "GappedHistory" ? "1-5,8-20" :
                        final && mode is ("AdvancedHead" or "ChangedRange") ? "11-20,21-21" : "1-20",
                    ["validated_ledger"] = new JsonObject { ["seq"] = head,
                        ["hash"] = Hash(mode == "InitialHeadConflict" || final && mode == "SameHeadConflict" ? 100u :
                            final && mode == "AdvancedHeadReusesHash" ? 9u : head) } };
                if (final && mode == "AdvancedHeadReusesHash") result["info"]!["validated_ledger"]!["seq"] = 21;
                break;
            case "ledger":
                var index = args["ledger_hash"] is {} h ? Convert.ToUInt32(h.GetValue<string>()[^8..], 16) : args["ledger_index"]!.ToJsonString() == "\"validated\"" ? 20u : args["ledger_index"]!.GetValue<uint>();
                result["validated"] = true; result["ledger_index"] = index; result["ledger_hash"] = Hash(index);
                result["ledger"] = new JsonObject { ["closed"] = true, ["ledger_index"] = index, ["ledger_hash"] = Hash(index),
                    ["parent_hash"] = mode == "BrokenChain" && index == 10 ? Hash(2) : Hash(index - 1),
                    ["close_time"] = (uint)(new DateTimeOffset(DateTime.SpecifyKind(Date, DateTimeKind.Utc)) - new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds + index - 10,
                    ["close_time_resolution"] = 10, ["close_flags"] = 0 };
                if (mode == "ReformattedHeader" && args["ledger_hash"] is not null)
                {
                    var ledger = result["ledger"]!.AsObject();
                    var parent = ledger["parent_hash"]!.DeepClone();
                    ledger.Remove("parent_hash");
                    ledger["parent_hash"] = parent;
                }
                if (mode == "ChangedHeader" && args["ledger_hash"] is not null) result["ledger"]!["parent_hash"] = Hash(1);
                break;
            case "account_info":
            case "account_lines":
                var account = args["account"]!.GetValue<string>();
                result["validated"] = true; result["ledger_index"] = 9; result["ledger_hash"] = mode == "WrongHash" ? Hash(8) : Hash(9); result["account"] = account;
                if (mode is "AccountAbsent" or "UnboundAbsent" or "Unavailable")
                {
                    result["status"] = "error"; result["error"] = mode == "Unavailable" ? "lgrNotFound" : "actNotFound";
                    if (mode == "UnboundAbsent") { result.Remove("validated"); result.Remove("ledger_hash"); result.Remove("ledger_index"); result.Remove("account"); }
                }
                else if (method == "account_info") result["account_data"] = new JsonObject { ["Account"] = account, ["Balance"] = Quantity, ["OwnerCount"] = 1 };
                else
                {
                    var lines = new JsonArray(); result["lines"] = lines;
                    if (mode is not ("NoTrustLines" or "Pagination"))
                    {
                        for (var i = 0; i < (mode == "AssetLimit" ? 16 : mode == "Duplicate" ? 2 : 1); i++)
                            lines.Add(new JsonObject { ["currency"] = mode == "BadCurrency" ? "usd" : mode == "AssetLimit" ? "A" + i.ToString("D2") : "USD", ["account"] = Issuer,
                                ["balance"] = mode == "Liability" ? "-2.5" : mode == "Unicode" ? "١" : Issued });
                    }
                    if (mode == "Pagination") result["marker"] = (args["marker"]?.GetValue<int>() ?? 0) + 1;
                    if (mode == "NullMarker") result["marker"] = null;
                }
                break;
            default: throw new InvalidDataException("Unexpected offline method.");
        }
        var response = JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["result"] = result });
        Transcript.Add((request.ToArray(), response.ToArray()));
        return Task.FromResult(response);
    }
    public static string Hash(uint n) => n.ToString("X64");
}
