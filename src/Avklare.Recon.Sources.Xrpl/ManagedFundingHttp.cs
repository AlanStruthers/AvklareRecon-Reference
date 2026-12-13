using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Avklare.Recon.Sources.Xrpl;

internal sealed record ManagedHttpReply(int Status, bool IsJson, byte[] Body, bool Complete);

internal delegate Task<ManagedHttpReply> ManagedHttpPost(Uri endpoint, byte[] body, int responseLimit, CancellationToken token);

internal static class ManagedFundingHttp
{
    internal static async Task<ManagedHttpReply> PostOnceAsync(Uri endpoint, byte[] body, int responseLimit, CancellationToken token)
    {
        if (endpoint.AbsoluteUri is not (XrplTestnetTransport.RippleEndpoint or OfflineManagedFunding.FaucetEndpoint))
            throw new InvalidOperationException("Unapproved managed Testnet destination.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = new HttpClient(CreateHandler(endpoint));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new SingleWriteContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
        };
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        var status = (int)response.StatusCode;
        var json = string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
        if (status is < 200 or >= 300 || !json || response.Content.Headers.ContentEncoding.Count != 0 ||
            response.Content.Headers.ContentLength > responseLimit)
            return new(status, json, [], false);
        var bytes = new byte[responseLimit];
        using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        var size = await input.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token);
        // An exact-size response with unknown length cannot prove its end without a further read.
        var complete = response.Content.Headers.ContentLength is { } length ? size == length : size < bytes.Length;
        return new(status, json, bytes[..size], complete);
    }

    internal static SocketsHttpHandler CreateHandler(Uri endpoint)
    {
        var connected = 0;
        return new()
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            // A fresh handler and exact HTTP/1.1 request avoid pool and protocol fallback.
            // This guard prevents a transparent reconnect from replaying a sent request.
            ConnectCallback = async (context, token) =>
            {
                if (!string.Equals(context.DnsEndPoint.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase) ||
                    context.DnsEndPoint.Port != endpoint.Port || Interlocked.Exchange(ref connected, 1) != 0)
                    throw new HttpRequestException("Managed Testnet connection reuse refused.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    internal sealed class SingleWriteContent(byte[] payload) : HttpContent
    {
        private int _sent;

        protected override bool TryComputeLength(out long length)
        {
            length = payload.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _sent, 1) != 0)
                throw new HttpRequestException("Managed Testnet request replay refused.");
            return stream.WriteAsync(payload, cancellationToken).AsTask();
        }

    }
}
