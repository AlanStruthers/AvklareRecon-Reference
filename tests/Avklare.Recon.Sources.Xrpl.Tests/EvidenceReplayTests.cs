using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class EvidenceReplayTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("avklare-replay-").FullName;
    private const string Raw = """{"result":{"info":{"build_version":"3.5.0-rc5"}}}""";
    private const string Name = "001-server_info.json";

    [Theory]
    [InlineData("intact")]
    [InlineData("altered")]
    [InlineData("omitted")]
    [InlineData("out-of-order")]
    [InlineData("traversal")]
    [InlineData("unsupported-build")]
    public async Task ReadsOnlyTheExpectedDigestCheckedResponse(string scenario)
    {
        var entry = Entry(scenario switch
        {
            "out-of-order" => "002-server_info.json",
            "traversal" => "../001-server_info.json",
            _ => Name
        });
        if (scenario == "unsupported-build")
            entry["sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Raw.Replace("rc5", "rc6"))));
        WriteManifest(entry);
        if (scenario != "omitted")
            File.WriteAllText(Path.Combine(_directory, Name), scenario is "altered" or "unsupported-build" ? Raw.Replace("rc5", "rc6") : Raw);
        using var evidence = await XrplEvidenceReplay.OpenAsync(_directory, default);
        using var client = new HttpClient(evidence, disposeHandler: false);
        Task<HttpResponseMessage> Send() => client.PostAsync(evidence.Endpoint,
            new StringContent("""{"method":"server_info","params":[{"api_version":2}]}"""));

        if (scenario == "intact")
        {
            using var response = await Send();
            Assert.Equal(Raw, await response.Content.ReadAsStringAsync());
            Assert.Equal("3.5.0-rc5", Assert.Single(evidence.EndpointBuilds));
            Assert.Throws<InvalidDataException>(evidence.RequireExhausted);
        }
        else if (scenario == "omitted")
            await Assert.ThrowsAsync<FileNotFoundException>(Send);
        else
            await Assert.ThrowsAsync<InvalidDataException>(Send);
    }

    [Theory]
    [InlineData("unknown-model")]
    [InlineData("wrong-codec")]
    [InlineData("interrupted")]
    [InlineData("oversize")]
    [InlineData("aggregate")]
    [InlineData("count")]
    public async Task RejectsUnsupportedOrOverBudgetManifests(string scenario)
    {
        var manifest = Manifest(Entry(Name));
        switch (scenario)
        {
            case "unknown-model": manifest["relevanceModel"] = "future"; break;
            case "wrong-codec": manifest["codec"] = "ripple-binary-codec@9"; break;
            case "interrupted": manifest["outcome"] = "Interrupted"; break;
            case "oversize":
                manifest["responses"]![0]!["bytes"] = XrplTestnetTransport.MaxResponseBytes + 1;
                break;
            case "aggregate":
                var entries = manifest["responses"]!.AsArray();
                for (var i = 0; i < 9; i++)
                    entries.Add(Entry(Name, XrplTestnetTransport.MaxResponseBytes));
                break;
            case "count": manifest["responses"] = new JsonArray(Entry(Name)); break;
        }
        File.WriteAllText(Path.Combine(_directory, "report.json"), manifest.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => XrplEvidenceReplay.OpenAsync(_directory, default));
    }

    [Fact]
    public async Task CancellationStopsBeforeReadingTheManifest()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            XrplEvidenceReplay.OpenAsync(_directory, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task RejectsAlteredHeaderEvenWithMatchingManifestDigest()
    {
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ledger-22581178-header.json"));
        raw = raw.Replace("\"close_time\":848857471", "\"close_time\":848857472");
        var name = "001-ledger.json";
        var bytes = Encoding.UTF8.GetBytes(raw);
        WriteManifest(new JsonObject
        {
            ["name"] = name, ["bytes"] = bytes.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes))
        });
        File.WriteAllBytes(Path.Combine(_directory, name), bytes);
        using var evidence = await XrplEvidenceReplay.OpenAsync(_directory, default);
        using var client = new HttpClient(evidence, disposeHandler: false);
        await Assert.ThrowsAsync<FormatException>(() => client.PostAsync(evidence.Endpoint,
            new StringContent("""{"method":"ledger","params":[{"api_version":2,"ledger_index":22581178}]}""")));
    }

    private void WriteManifest(JsonObject entry) =>
        File.WriteAllText(Path.Combine(_directory, "report.json"), Manifest(entry).ToJsonString());

    private static JsonObject Manifest(JsonObject entry)
    {
        var files = new JsonArray(entry);
        for (var i = 2; i <= 8; i++)
            files.Add(Entry($"{i:D3}-ledger.json"));
        return new JsonObject
        {
            ["experiment"] = "xrpl-testnet-independent-ledger-v1",
            ["outcome"] = "Completed", ["failure"] = null, ["networkId"] = 1,
            ["endpoint"] = XrplTestnetTransport.RippleEndpoint, ["session"] = $"testnet-1-session-{Guid.NewGuid():N}",
            ["account"] = "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa", ["first"] = 22581179, ["last"] = 22581179,
            ["codec"] = XrplEvidenceReplay.Codec, ["relevanceModel"] = XrplEvidenceReplay.OriginalModel,
            ["responses"] = files
        };
    }

    private static JsonObject Entry(string name, int? length = null) => new()
    {
        ["name"] = name, ["bytes"] = length ?? Raw.Length,
        ["sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Raw)))
    };

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_directory))
            File.Delete(file);
        Directory.Delete(_directory);
    }
}
