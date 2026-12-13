using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Avklare.Recon.Sources.Xrpl;

/// <summary>Supplies retained responses to the live verifier through a terminal, file-only handler.</summary>
public sealed class XrplEvidenceReplay : HttpMessageHandler
{
    public const string OriginalModel = "rippled/4a4fded2eba11427c48ce3f24d9c1aea5e7a9d17";
    public const string Codec = "ripple-binary-codec@2.11.0";
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const int MaxResponses = 85; // 33 initial headers, 32 binary, 16 index, 2 identity, 2 final headers.
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<string, int, CancellationToken, Task<byte[]>> _read;
    private readonly (string Name, uint Bytes, string Hash)[] _files;
    private readonly HashSet<string> _endpointBuilds = new(StringComparer.Ordinal);
    private int _next;

    private XrplEvidenceReplay(JsonElement manifest, Func<string, int, CancellationToken, Task<byte[]>> read)
    {
        _read = read;
        Manifest = manifest;
        if (manifest.Text("experiment") != "xrpl-testnet-independent-ledger-v1" ||
            manifest.Text("codec") != Codec || manifest.Text("relevanceModel") != OriginalModel)
            throw new InvalidDataException("Unsupported evidence format, codec or original relevance model.");
        if (manifest.Text("outcome") != "Completed" ||
            !manifest.TryGetProperty("failure", out var failure) || failure.ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("An interrupted evidence run cannot establish a completed replay.");
        if (manifest.Number("networkId") != 1 || !Session.StartsWith("testnet-1-session-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(Session.AsSpan("testnet-1-session-".Length), "N", out _))
            throw new InvalidDataException("Invalid retained Testnet session identity.");
        if (Endpoint is not (XrplTestnetTransport.RippleEndpoint or XrplTestnetTransport.LabsEndpoint or XrplTestnetTransport.HoneyclusterEndpoint))
            throw new InvalidDataException("The evidence endpoint is outside the Testnet allowlist.");
        XrplTestnetSession.ValidateScope(Account, "XRP", null, First, Last);
        var files = manifest.Require("responses", JsonValueKind.Array);
        if (files.GetArrayLength() is < 8 or > MaxResponses)
            throw new InvalidDataException("Invalid retained response count.");
        _files = files.EnumerateArray().Select(row =>
            (row.Text("name"), row.Number("bytes"), row.Hash("sha256"))).ToArray();
        if (_files.Any(row => row.Bytes is 0 or > XrplTestnetTransport.MaxResponseBytes) ||
            _files.Sum(row => (long)row.Bytes) > XrplLedgerExperiment.MaxAggregateBytes)
            throw new InvalidDataException("Retained evidence exceeds the response byte budget.");
    }

    public JsonElement Manifest { get; }
    public string Endpoint => Manifest.Text("endpoint");
    public string Session => Manifest.Text("session");
    public string Account => Manifest.Text("account");
    public uint First => Manifest.Number("first");
    public uint Last => Manifest.Number("last");
    public IReadOnlyCollection<string> EndpointBuilds => _endpointBuilds.Order(StringComparer.Ordinal).ToArray();

    public static async Task<XrplEvidenceReplay> OpenAsync(string directory, CancellationToken token,
        Action<string, byte[]>? observe = null)
    {
        var fullPath = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows() && (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network))
            throw new InvalidDataException("Replay requires a local evidence directory.");
        var path = new DirectoryInfo(fullPath);
        for (var ancestor = path; ancestor is not null; ancestor = ancestor.Parent)
            if (File.GetAttributes(ancestor.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Evidence directory paths must not traverse filesystem links.");
        var bytes = await ReadFileAsync(Path.Combine(path.FullName, "report.json"), MaxManifestBytes, exact: false, token);
        observe?.Invoke("report.json", bytes);
        return Open(bytes, async (name, length, ct) =>
        {
            var payload = await ReadFileAsync(Path.Combine(path.FullName, name), length, exact: true, ct);
            observe?.Invoke(name, payload);
            return payload;
        });
    }

    public static XrplEvidenceReplay Open(byte[] report, Func<string, int, CancellationToken, Task<byte[]>> read)
    {
        if (report.Length is 0 or > MaxManifestBytes)
            throw new InvalidDataException("Invalid retained report size.");
        using var document = JsonDocument.Parse(report, StrictJson);
        return new XrplEvidenceReplay(document.RootElement.Clone(), read);
    }

    public void RequireExhausted()
    {
        if (_next != _files.Length)
            throw new InvalidDataException("Retained evidence contains unexpected trailing responses.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (_next == _files.Length)
            throw new InvalidDataException("A required retained response is missing.");
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != Endpoint)
            throw new InvalidDataException("Replay request conflicts with the retained endpoint.");
        using var requestDocument = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token), StrictJson);
        var envelope = requestDocument.RootElement;
        var method = envelope.Text("method");
        var parameters = envelope.GetProperty("params")[0];
        var (name, length, digest) = _files[_next];
        var rawBinary = method == "ledger" && parameters.TryGetProperty("ledger_hash", out _);
        var prefix = $"{_next + 1:D3}-";
        if (!rawBinary && name != $"{prefix}{method}.json" ||
            rawBinary && !IsBinaryName(name, prefix))
            throw new InvalidDataException("Retained response ordering or filename does not match the replay request.");
        var bytes = await _read(name, (int)length, token);
        if (bytes.Length != length || Convert.ToHexString(SHA256.HashData(bytes)) != digest)
            throw new InvalidDataException($"Retained response digest mismatch for {name}.");

        using var responseDocument = JsonDocument.Parse(bytes, StrictJson);
        var result = responseDocument.RootElement.Require("result", JsonValueKind.Object);
        if (method == "server_info")
        {
            var build = result.Require("info", JsonValueKind.Object).Text("build_version");
            if (build is not ("3.4.0" or "3.5.0-rc5"))
                throw new InvalidDataException($"Unsupported retained rippled build '{build}'.");
            _endpointBuilds.Add(build);
        }
        if (method == "ledger")
        {
            if (rawBinary)
            {
                if (name != $"{prefix}ledger-binary-{result.ValidatedLedger()}.json" ||
                    result.Hash("ledger_hash") != parameters.Hash("ledger_hash"))
                    throw new InvalidDataException("Retained binary response identifies a different ledger.");
            }
            else
                XrplTransactionTree.CheckJsonHeader(result);
        }
        if (method == "account_tx" && result.TryGetProperty("request", out var echoed) &&
            !JsonElement.DeepEquals(echoed, parameters))
            throw new InvalidDataException("Retained account-index request echo differs from replay pagination.");
        _next++;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Utf8.GetString(bytes), Utf8) };
    }

    private static bool IsBinaryName(string name, string prefix)
    {
        var start = prefix + "ledger-binary-";
        return name.Length > start.Length + 5 && name.StartsWith(start, StringComparison.Ordinal) &&
            name.EndsWith(".json", StringComparison.Ordinal) &&
            uint.TryParse(name.AsSpan(start.Length, name.Length - start.Length - 5), out var index) &&
            name == $"{start}{index}.json";
    }

    private static async Task<byte[]> ReadFileAsync(string path, int limit, bool exact, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Retained evidence must use regular files without filesystem links.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length <= 0 || length > limit || exact && length != limit)
            throw new InvalidDataException($"Invalid retained file size for {Path.GetFileName(path)}.");
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, token);
        if (await stream.ReadAsync(new byte[1], token) != 0)
            throw new InvalidDataException("Retained evidence file grew during replay.");
        return bytes;
    }
}
