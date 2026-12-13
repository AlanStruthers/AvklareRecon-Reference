using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Avklare.Recon.Sources.Xrpl;

/// <summary>The injected client must disable redirects. Use CreateClient for production calls.</summary>
public sealed class XrplTestnetTransport : IXrplTransport
{
    public const string RippleEndpoint = "https://s.altnet.rippletest.net:51234/";
    public const string LabsEndpoint = "https://testnet.xrpl-labs.com/";
    public const string HoneyclusterEndpoint = "https://testnet.honeycluster.io/";
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxAttempts = 2;
    private readonly HttpClient _client;
    private readonly int _maxRequests;
    private readonly int _maxAggregateBytes;
    private int _requests;

    public XrplTestnetTransport(HttpClient client, string endpoint) : this(client, endpoint, 192, int.MaxValue) { }

    internal XrplTestnetTransport(HttpClient client, string endpoint, int maxRequests, int maxAggregateBytes)
    {
        _client = client;
        _maxRequests = maxRequests;
        _maxAggregateBytes = maxAggregateBytes;
        Endpoint = endpoint is RippleEndpoint or LabsEndpoint or HoneyclusterEndpoint
            ? new Uri(endpoint) : throw new ArgumentException("Use a documented, allowlisted XRPL Testnet HTTPS endpoint.");
    }

    public Uri Endpoint { get; }
    internal int BytesReceived { get; private set; }
    internal int Attempts => _requests;

    public static HttpClient CreateClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken) =>
        SendCoreAsync(request, binaryLedger: false, cancellationToken);

    internal Task<string> ReadBinaryLedgerAsync(string hash, CancellationToken cancellationToken) =>
        SendCoreAsync(new JsonObject
        {
            ["method"] = "ledger",
            ["params"] = new JsonArray(new JsonObject
            {
                ["api_version"] = 2, ["ledger_hash"] = hash, ["transactions"] = true,
                ["expand"] = true, ["binary"] = true
            })
        }, binaryLedger: true, cancellationToken);

    private async Task<string> SendCoreAsync(JsonObject request, bool binaryLedger, CancellationToken cancellationToken)
    {
        var method = request["method"]?.GetValue<string>();
        if (method is not ("server_info" or "ledger" or "account_info" or "account_lines" or "account_tx"))
            throw new ArgumentException("XRPL Testnet RPC method is outside the read allowlist.");
        if (request.Count != 2 || request["params"] is not JsonArray { Count: 1 } parameters ||
            parameters[0] is not JsonObject arguments || arguments["api_version"]?.GetValue<int>() != 2)
            throw new ArgumentException("Expected one XRPL API v2 parameter object.");
        if (method == "ledger" && !binaryLedger && arguments.Any(field => field.Key is not ("api_version" or "ledger_index")))
            throw new ArgumentException("The live ledger method supports header reads only.");
        if (method == "account_tx" &&
            (arguments.Any(field => field.Key is not ("api_version" or "account" or "ledger_index_min" or
                "ledger_index_max" or "forward" or "limit" or "marker")) ||
             arguments["ledger_index_min"] is not JsonValue min || !min.TryGetValue<uint>(out var first) ||
             arguments["ledger_index_max"] is not JsonValue max || !max.TryGetValue<uint>(out var last) ||
             first < 2 || last < first || last - first >= XrplTestnetSession.MaxLedgers))
            throw new ArgumentException("XRPL account_tx requires bounded, numeric Testnet ledger indices.");

        var json = request.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _requests) > _maxRequests)
            {
                Interlocked.Decrement(ref _requests);
                throw new InvalidDataException($"XRPL request limit ({_maxRequests}) exceeded. Narrow the interval.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.RequestMessage?.RequestUri is { } actual && actual != Endpoint ||
                    (int)response.StatusCode is >= 300 and < 400)
                    throw new InvalidDataException("Redirected XRPL Testnet response refused.");
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"XRPL {method} HTTP {(int)response.StatusCode}.", null, response.StatusCode);
                if (response.Content.Headers.ContentLength > MaxResponseBytes)
                    throw new InvalidDataException("XRPL response exceeds 2 MiB. Narrow the interval or use another allowlisted endpoint.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var body = new MemoryStream();
                var buffer = new byte[8192];
                while (true)
                {
                    var readLimit = _maxAggregateBytes == int.MaxValue ? buffer.Length :
                        Math.Min(buffer.Length, _maxAggregateBytes - BytesReceived + 1);
                    var count = await stream.ReadAsync(buffer.AsMemory(0, readLimit), timeout.Token);
                    if (count == 0)
                        break;
                    if (_maxAggregateBytes != int.MaxValue)
                    {
                        BytesReceived += count;
                        if (BytesReceived > _maxAggregateBytes)
                            throw new InvalidDataException("XRPL aggregate response byte limit exceeded. Narrow the interval.");
                    }
                    if (body.Length + count > MaxResponseBytes)
                        throw new InvalidDataException("XRPL response exceeds 2 MiB. Narrow the interval or use another allowlisted endpoint.");
                    body.Write(buffer, 0, count);
                }
                try
                {
                    return new UTF8Encoding(false, true).GetString(body.GetBuffer(), 0, (int)body.Length);
                }
                catch (DecoderFallbackException ex)
                {
                    throw new InvalidDataException("XRPL response was not valid UTF-8.", ex);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxAttempts)
                    throw new TimeoutException($"XRPL {method} timed out after {MaxAttempts} attempts.");
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                // Retry the same pinned public read.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    private static bool IsTransient(HttpRequestException error) => error.StatusCode is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded;
}
