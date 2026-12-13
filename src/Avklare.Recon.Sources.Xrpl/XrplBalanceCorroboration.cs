using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplBalanceExchange(string Request, string Response);
public sealed record XrplBalanceTranscript(string Endpoint, string Session, IReadOnlyList<XrplBalanceExchange> Exchanges);
public sealed record XrplCorroboratedBalance(string LedgerHash, BalanceObservation Observation,
    XrplBalanceStatus EvidenceStatus, IReadOnlyList<XrplBalanceTranscript> Transcripts);

public static class XrplBalanceCorroboration
{
    public static async Task<XrplCorroboratedBalance> VerifyAsync(AccountAsset scope, XrplExperimentLedger header,
        XrplBalanceTranscript first, XrplBalanceTranscript second, Func<string, XrplOperatorQualification?> qualify,
        CancellationToken token)
    {
        if (first.Endpoint == second.Endpoint || string.IsNullOrWhiteSpace(first.Session) ||
            string.IsNullOrWhiteSpace(second.Session) || first.Session == second.Session)
            throw new InvalidDataException("Balance evidence requires separate source sessions.");
        var a = qualify(first.Endpoint);
        var b = qualify(second.Endpoint);
        if (!XrplHeaderTrust.Independent(a, b))
            throw new InvalidDataException("Historical balance operators and backends are not independently qualified.");

        var opening = await Read(first);
        var closing = await Read(second);
        if (opening.Observation is not { } observed || closing.Observation is not { } other ||
            observed.Quantity != other.Quantity || opening.Status != closing.Status)
            throw new InvalidDataException("Historical balance evidence is unavailable, ambiguous, or disagrees.");
        return new(header.Hash, observed, opening.Status, [first, second]);

        async Task<XrplBalanceRead> Read(XrplBalanceTranscript transcript)
        {
            var replay = new BalanceTranscriptTransport(transcript.Exchanges);
            var result = await new XrplBalanceSource(replay, new Dictionary<uint, string> { [header.Ledger] = header.Hash })
                .ReadAsync(scope, header.Ledger, token);
            if (replay.Consumed != transcript.Exchanges.Count)
                throw new InvalidDataException("Historical balance transcript contains unused responses.");
            return result;
        }
    }

    private sealed class BalanceTranscriptTransport(IReadOnlyList<XrplBalanceExchange> exchanges) : IXrplTransport
    {
        public int Consumed { get; private set; }

        public Task<string> SendAsync(JsonObject request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (exchanges.Count is < 1 or > 16 || Consumed >= exchanges.Count)
                throw new InvalidDataException("Historical balance transcript is missing a bounded response.");
            var exchange = exchanges[Consumed++];
            if (exchange.Request.Length > 8192 || exchange.Response.Length > XrplTestnetTransport.MaxResponseBytes)
                throw new InvalidDataException("Historical balance exchange exceeds its replay budget.");
            using var expected = JsonDocument.Parse(exchange.Request, new JsonDocumentOptions { AllowDuplicateProperties = false });
            using var actual = JsonDocument.Parse(request.ToJsonString());
            using var response = JsonDocument.Parse(exchange.Response, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement))
                throw new InvalidDataException("Historical balance request differs from its intended account, asset or boundary.");
            return Task.FromResult(exchange.Response);
        }
    }
}
