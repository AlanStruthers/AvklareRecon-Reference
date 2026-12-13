using System.Text.Json;
using System.Text.Json.Nodes;

namespace Avklare.Recon.Sources.Xrpl.Tests;

internal sealed class FakeTransport(params string[] responses) : IXrplTransport
{
    private readonly Queue<string> _responses = new(responses);

    public List<JsonElement> Requests { get; } = [];
    public JsonElement Parameters(int index) => Requests[index].GetProperty("params")[0];

    public Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(JsonSerializer.SerializeToElement(request));
        return Task.FromResult(_responses.Dequeue());
    }
}
