using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public static class XrplCaptureDiagnostic
{
    public static async Task<CaptureDiagnostic> AssessAsync(DiagnosticCaptureInput[] inputs,
        BindingHeader[] headers, BindingRecord[] records, DiagnosticFinancialMovement[] movements,
        string account, string[] unresolved, string coverage, string trust, string decoder, string model,
        string dependencyLock, CancellationToken token)
    {
        if (inputs.Length is < 1 or > 16 || inputs.Select(i => i.ReconciliationId).Distinct().Count() != inputs.Length ||
            inputs.Select(i => (i.Currency,i.Issuer)).Distinct().Count() != inputs.Length || headers.Length is < 2 or > 33)
            throw new InvalidDataException("Use a distinct bounded reconciliation and asset set with retained headers.");
        var first = headers[0].Ledger + 1;
        var last = headers[^1].Ledger;
        if (last - first + 2 != headers.Length || headers.Where((h,i) => h.Ledger != first-1+i ||
            i > 0 && h.ParentHash != headers[i-1].Hash).Any() || records.Length > 4096 ||
            records.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != records.Length ||
            records.Any(r => !headers.Any(h => h.Ledger == r.Ledger && h.Hash == r.LedgerHash) ||
                r.Ledger < first || r.Ledger > last))
            throw new InvalidDataException("Invalid retained financial record set or header chain.");
        var assets = new List<DiagnosticAsset>();
        foreach (var input in inputs.OrderBy(i => i.Currency,StringComparer.Ordinal).ThenBy(i => i.Issuer,StringComparer.Ordinal))
        {
            if (input.Source != "xrpl" || input.State != 1 || input.Network != inputs[0].Network || input.Account != account ||
                !input.Network.StartsWith("testnet-1-session-",StringComparison.Ordinal) ||
                !Guid.TryParseExact(input.Network.AsSpan("testnet-1-session-".Length),"N",out _) ||
                input.First != first || input.Last != last || input.Pages.Length is < 1 or > 16)
                throw new InvalidDataException("Capture identity, seal, account or interval does not match retained evidence.");
            XrplTestnetSession.ValidateScope(account,input.Currency,input.Issuer,first,last);
            string? endpoint = null;
            var anchored = false;
            foreach (var page in input.Pages)
            {
                using var document = JsonDocument.Parse(page.Raw);
                var root = document.RootElement;
                if (!root.TryGetProperty("headers",out var pins)) continue;
                if (root.GetProperty("networkId").GetInt32() != 1 || root.GetProperty("session").GetString() != input.Network)
                    throw new InvalidDataException("Capture transcript has a different Testnet session.");
                var captured = pins.EnumerateArray().Select(raw =>
                {
                    using var header = JsonDocument.Parse(raw.GetString()!);
                    var result = header.RootElement.GetProperty("result");
                    var ledger = result.GetProperty("ledger");
                    return new BindingHeader(result.GetProperty("ledger_index").GetInt64(),
                        result.GetProperty("ledger_hash").GetString()!,ledger.GetProperty("parent_hash").GetString()!,
                        ledger.GetProperty("transaction_hash").GetString()!);
                }).ToArray();
                if (!captured.SequenceEqual(headers)) throw new InvalidDataException("Capture ledger history differs, including boundary hashes.");
                var source = root.GetProperty("endpoint").GetString()!;
                _ = XrplHeaderTrust.PublicQualification(source); // allowlist only, never qualifies an operator
                if (endpoint is not null && endpoint != source) throw new InvalidDataException("Conflicting capture endpoints.");
                endpoint = source;
                anchored = true;
            }
            if (!anchored) throw new InvalidDataException("Capture lacks retained opening-through-closing anchors.");
            var expected = records.Select(r => (r.Id,r.Ledger,r.LedgerHash,r.TransactionIndex)).ToHashSet();
            var capturedRecords = input.Records.Select(r =>
            {
                using var raw = JsonDocument.Parse(r.Raw);
                return (r.Id,r.Ledger,raw.RootElement.GetProperty("ledger_hash").GetString()!,
                    raw.RootElement.GetProperty("meta").GetProperty("TransactionIndex").GetUInt32());
            }).ToArray();
            var membership = unresolved.Length != 0 ? "Unknown" :
                expected.Count == records.Length && capturedRecords.Length == expected.Count && expected.SetEquals(capturedRecords) ? "Matched" : "Mismatch";
            var relevant = movements.Where(m => m.Currency == input.Currency && m.Issuer == input.Issuer)
                .Select(m => new BindingMovement(m.RecordId,m.Component,m.Quantity)).ToArray();
            var comparison = unresolved.Length != 0 ? "Unknown" :
                relevant.Distinct().Count() == relevant.Length && relevant.Length == input.Movements.Length &&
                relevant.ToHashSet().SetEquals(input.Movements) ? "Matched" : "Mismatch";
            var network = new SourceNetworkId(input.Source,input.Network);
            var asset = input.Issuer is null ? AssetId.Native(network,input.Currency) : AssetId.Issued(network,input.Currency,input.Issuer);
            var scope = new ReconciliationScope(new AccountAsset(new AccountId(network,account),asset),new(first,last));
            var history = new CapturedHistory(scope,input.Records.Select(r => new SourceRecord(new(network,r.Id),r.Ledger)),
                input.Movements.Select(m => new Movement(new(new(network,m.RecordId),scope.AccountAsset,m.Component),ExactQuantity.Parse(m.Quantity))));
            // Compare the persisted calculation using its original observations before applying the stronger
            // retained-response evidence gates. SQL performs the same consistency check without arithmetic.
            var persisted = Reconciliation.Calculate(history,Stored(input.Opening),Stored(input.Closing)).Balance;
            if (input.ReconciliationBalance is null || DiagnosticBalanceSnapshot.From(persisted) != input.ReconciliationBalance)
                throw new InvalidDataException("Persisted reconciliation outcome or exact quantities differ from C# recalculation.");
            var opening = await Observation(input.Opening,input.OpeningPayload,headers[0]);
            var closing = await Observation(input.Closing,input.ClosingPayload,headers[^1]);
            var balance = Reconciliation.Calculate(history,opening,closing).Balance;
            assets.Add(new(input.ReconciliationId,input.RunId,input.Currency,input.Issuer,input.Opening,input.Closing,
                membership,comparison,balance.Status.ToString(),opening is not null && closing is not null ? "Matched" : "Unknown",
                balance.CapturedMovementTotal.ToString(),balance.CalculatedClosing?.ToString(),balance.Difference?.ToString(),
                opening is not null,closing is not null,opening is not null && closing is not null ? "Full" :
                    opening is not null || closing is not null ? "Partial" : "Unavailable",(int)balance.Reasons));

            BalanceObservation? Stored(DiagnosticObservation? observation) => observation is null ? null :
                new(scope.AccountAsset,observation.Ledger,ExactQuantity.Parse(observation.Quantity),new(network,observation.EvidenceId));

            async Task<BalanceObservation?> Observation(DiagnosticObservation? observation,string? payload,BindingHeader pin)
            {
                if (observation is null || payload is null) return null;
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    var value = doc.RootElement;
                    if (value.GetProperty("endpoint").GetString() != endpoint || value.GetProperty("ledger").GetInt64() != pin.Ledger ||
                        value.GetProperty("ledgerHash").GetString() != pin.Hash || observation.Ledger != pin.Ledger) return null;
                    var responses = value.GetProperty("responses").EnumerateArray().Select(r => r.GetString()!).ToArray();
                    var replay = new BalanceReplay(responses);
                    var read = await new XrplBalanceSource(replay,new Dictionary<uint,string>{{checked((uint)pin.Ledger),pin.Hash}})
                        .ReadAsync(scope.AccountAsset,pin.Ledger,token);
                    if (replay.Remaining != 0 || read.Status.ToString() != value.GetProperty("status").GetString() ||
                        read.Observation is not { } observed || observed.Quantity.ToString() != observation.Quantity ||
                        observed.Evidence.Value != observation.EvidenceId) return null;
                    return observed;
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException or KeyNotFoundException or XrplRpcException)
                { return null; }
            }
        }
        var omittedAsset = movements.Any(m => !inputs.Any(i => i.Currency == m.Currency && i.Issuer == m.Issuer));
        var binding = unresolved.Length != 0 ? "Unknown" : omittedAsset || assets.Any(a => a.Membership == "Mismatch" || a.Movements == "Mismatch") ?
            "Mismatch" : assets.All(a => a.Membership == "Matched" && a.Movements == "Matched") ? "Matched" : "Unknown";
        return new(3,CaptureDiagnostic.Contract,inputs[0].Network,account,first,last,headers,records,movements,assets.ToArray(),
            binding,coverage,trust,"MatchesRetainedHeaders","Unqualified",unresolved,decoder,model,dependencyLock);
    }

    private sealed class BalanceReplay(string[] responses) : IXrplTransport
    {
        private int _position;
        public int Remaining => responses.Length-_position;
        public Task<string> SendAsync(JsonObject request,CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (responses.Length is < 1 or > 16 || Remaining <= 0 || responses[_position].Length > XrplTestnetTransport.MaxResponseBytes)
                throw new InvalidDataException("Missing or oversized retained balance response.");
            return Task.FromResult(responses[_position++]);
        }
    }
}
