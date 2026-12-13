using System.Security.Cryptography;

namespace Avklare.Recon.Application;

public sealed record OfflineOpeningExchange(byte[] Request, string RequestSha256, byte[] Response, string ResponseSha256);
public sealed record OfflineOpeningCapture(string Endpoint, IReadOnlyList<OfflineOpeningExchange> Exchanges);

// Exact retained UTF-8 bytes in a bounded, operator-supplied capture. No sockets or callbacks.
public sealed class OfflineOpeningTransport : IOfflineOpeningTransport
{
    private readonly OfflineOpeningExchange[] _exchanges;
    private int _next;
    public string Endpoint { get; }
    public OfflineOpeningTransport(OfflineOpeningCapture capture)
    {
        if (!Uri.TryCreate(capture.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "offline" ||
            !capture.Endpoint.StartsWith("offline://", StringComparison.Ordinal) || capture.Endpoint.Length <= 10 || !char.IsAsciiLetterOrDigit(capture.Endpoint[10]) ||
            string.IsNullOrEmpty(uri.Host) || capture.Endpoint.Length > 256 || capture.Endpoint.Any(c => c is < '!' or > '~') ||
            capture.Exchanges.Count is < 1 or > 96 || capture.Exchanges.Sum(e => (long)e.Response.Length) > 16 * 1024 * 1024)
            throw new InvalidDataException("Invalid offline capture bounds.");
        Endpoint = capture.Endpoint;
        _exchanges = capture.Exchanges.Select(e =>
        {
            if (e.Request.Length is < 1 or > 8192 || e.Response.Length is < 1 or > 2097152 ||
                Convert.ToHexString(SHA256.HashData(e.Request)) != e.RequestSha256 || Convert.ToHexString(SHA256.HashData(e.Response)) != e.ResponseSha256)
                throw new InvalidDataException("Offline capture digest or byte limit mismatch.");
            return e with { Request = e.Request.ToArray(), Response = e.Response.ToArray() };
        }).ToArray();
    }
    public Task<byte[]> SendAsync(byte[] request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var next = _next++;
        if (next >= _exchanges.Length || !request.AsSpan().SequenceEqual(_exchanges[next].Request)) throw new InvalidDataException("Offline request does not match retained capture.");
        return Task.FromResult(_exchanges[next].Response.ToArray());
    }
}
