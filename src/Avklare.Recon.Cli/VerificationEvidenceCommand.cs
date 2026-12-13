using System.Reflection;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;

namespace Avklare.Recon.Cli;

internal static class VerificationEvidenceCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const int MaxToolBytes = 4 * 1024 * 1024;

    private sealed record FileRef(int Ordinal, string Kind, int ByteLength, string Sha256, string Name);
    private sealed record EndpointEvidence(string Endpoint, string Session, string Attribution, string Qualification,
        IReadOnlyList<XrplExperimentLedger> Headers, JsonElement? Result, string? ReplayFailure);

    public static async Task<int> PublishAsync(SqlVerificationStore store, Guid operation, Guid? parent,
        string[] directories, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(XrplTestnetSession.RunTimeout);
        var files = new List<(string Name, VerificationPayload Payload)>();
        var totalResponses = 0L;
        void Add(string name, string kind, byte[] bytes)
        {
            if (bytes.Length is 0 or > MaxFileBytes || files.Count == 180)
                throw new InvalidDataException("A verification evidence file exceeds its bounded storage limits.");
            if (kind == "response" && (totalResponses += bytes.Length) > XrplLedgerExperiment.MaxAggregateBytes)
                throw new InvalidDataException("The combined endpoint responses exceed 16 MiB.");
            files.Add((name, VerificationPayload.Create(files.Count + 1, kind, bytes)));
        }

        foreach (var artifact in await ReadToolchainAsync(deadline.Token))
            Add(artifact.Name, "replay", artifact.Bytes);

        var endpoints = new List<EndpointEvidence>();
        var observations = new List<XrplHeaderObservation>();
        uint first = 0, last = 0;
        string account = "";
        var startedUtc = DateTimeOffset.MaxValue;
        var finishedUtc = DateTimeOffset.MinValue;
        for (var slot = 0; slot < directories.Length; slot++)
        {
            var prefix = $"{slot + 1}/";
            using var source = await XrplEvidenceReplay.OpenAsync(directories[slot], deadline.Token,
                (name, bytes) => Add(prefix + name, name == "report.json" ? "report" : "response", bytes));
            if (slot == 0)
                (first, last, account) = (source.First, source.Last, source.Account);
            else if (source.First != first || source.Last != last || source.Account != account)
                throw new InvalidDataException("The retained endpoints have different ledger or account scopes.");
            var (start, finish) = ObservationTimes(source.Manifest);
            if (start < startedUtc) startedUtc = start;
            if (finish > finishedUtc) finishedUtc = finish;
            var endpoint = await ReadEndpointAsync(source, deadline.Token);
            endpoints.Add(endpoint);
            if (endpoint.ReplayFailure is null)
                observations.Add(new(source.Endpoint, source.Session, 1, endpoint.Headers));
        }

        var decision = Decide(first, last, endpoints, observations);
        var outcome = decision.Failure is null ? "completed" : "failed";
        var coverage = AssessCoverage(decision, endpoints);
        var manifest = JsonSerializer.Serialize(new
        {
            version = 1, operationId = operation, parentId = parent, session = operation, networkId = 1,
            first, last, accounts = new[] { account }, endpoints, policy = XrplHeaderTrust.PublicPolicy,
            decision.Trust, outcome, coverage, decision.Failure, startedUtc, finishedUtc,
            balanceAgreement = "NotAssessed",
            operatorProvenance = "https://xrpl.org/docs/tutorials/public-servers",
            protocolLimits = "Retained endpoint attestations, pinned account-discovery model and historical Testnet session.",
            toolchain = new
            {
                build = typeof(VerificationEvidenceCommand).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
                codec = XrplEvidenceReplay.Codec, model = LedgerReplayCommand.ReviewedModel,
                classifier = LedgerReplayCommand.ReviewedScript, dependencyLock = LedgerReplayCommand.OriginalLock
            },
            files = files.Select(file => new FileRef(file.Payload.Ordinal, file.Payload.Kind,
                file.Payload.ByteLength, Convert.ToHexString(file.Payload.Sha256), file.Name))
        }, Json);
        await store.PublishAsync(new(operation, manifest, VerificationPublication.HashManifest(manifest),
            files.Select(file => file.Payload).ToArray()), deadline.Token);
        Console.WriteLine($"operation={operation:D} trust={decision.Trust} outcome={outcome} coverage={coverage}");
        if (decision.Failure is not null)
            Console.Error.WriteLine(decision.Failure);
        return decision.Failure is null ? 0 : 6;
    }

    public static async Task<int> ReplayAsync(SqlVerificationStore store, Guid operation, CancellationToken token)
    {
        var envelope = await ReplayRecordedAsync(store, operation, token);
        Console.WriteLine(JsonSerializer.Serialize(envelope, Json));
        return envelope.GetProperty("failure").ValueKind == JsonValueKind.Null ? 0 : 6;
    }

    internal static async Task<JsonElement> ReplayRecordedAsync(SqlVerificationStore store, Guid operation,
        CancellationToken token, Action<XrplEvidenceReplay, XrplLedgerExperiment>? verified = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(XrplTestnetSession.RunTimeout);
        var publication = await store.ReadAsync(operation, deadline.Token)
            ?? throw new InvalidDataException("Verification publication was not found.");
        using var document = JsonDocument.Parse(publication.Manifest);
        var envelope = document.RootElement;
        if (envelope.GetProperty("operationId").GetGuid() != operation ||
            envelope.GetProperty("policy").GetString() != XrplHeaderTrust.PublicPolicy)
            throw new InvalidDataException("Unexpected publication operation or policy.");
        var refs = envelope.GetProperty("files").Deserialize<FileRef[]>(Json)
            ?? throw new InvalidDataException("Missing publication file references.");
        var files = new Dictionary<string, VerificationPayload>(StringComparer.Ordinal);
        var payloads = publication.Payloads.ToDictionary(payload => payload.Ordinal);
        foreach (var item in refs)
        {
            if (!payloads.Remove(item.Ordinal, out var payload) || item.Kind != payload.Kind ||
                item.ByteLength != payload.ByteLength || item.Sha256 != Convert.ToHexString(payload.Sha256) ||
                !files.TryAdd(item.Name, payload))
                throw new InvalidDataException("Publication manifest references conflict with stored evidence.");
        }
        if (payloads.Count != 0)
            throw new InvalidDataException("Publication contains unreferenced evidence.");
        foreach (var tool in await ReadToolchainAsync(deadline.Token))
            if (!Take(files, tool.Name, "replay").Bytes.AsSpan().SequenceEqual(tool.Bytes))
                throw new InvalidDataException($"Replay toolchain mismatch for {tool.Name}; use the matching archived build.");

        var endpoints = envelope.GetProperty("endpoints").EnumerateArray().ToArray();
        var observations = new List<XrplHeaderObservation>();
        var recomputed = new List<EndpointEvidence>();
        var first = envelope.GetProperty("first").GetUInt32();
        var last = envelope.GetProperty("last").GetUInt32();
        var account = envelope.GetProperty("accounts")[0].GetString();
        for (var i = 0; i < endpoints.Length; i++)
        {
            var prefix = $"{i + 1}/";
            using var source = XrplEvidenceReplay.Open(Take(files, prefix + "report.json", "report").Bytes,
                (name, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(Take(files, prefix + name, "response").Bytes);
                });
            var recorded = await ReadEndpointAsync(source, deadline.Token, experiment => verified?.Invoke(source, experiment));
            if (first != source.First || last != source.Last || account != source.Account ||
                !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(recorded, Json), endpoints[i]))
                throw new InvalidDataException("Recomputed endpoint outcome differs from the publication.");
            if (recorded.ReplayFailure is null)
                observations.Add(new(source.Endpoint, source.Session, 1, recorded.Headers));
            recomputed.Add(recorded);
        }
        var decision = Decide(first, last, recomputed, observations);
        if (files.Count != 0 || decision.Trust != envelope.GetProperty("trust").GetString() ||
            decision.Failure != envelope.GetProperty("failure").GetString() ||
            (decision.Failure is null ? "completed" : "failed") != envelope.GetProperty("outcome").GetString() ||
            AssessCoverage(decision, recomputed) != envelope.GetProperty("coverage").GetString())
            throw new InvalidDataException("Recomputed header trust differs from the publication.");
        return envelope.Clone();
    }

    private static VerificationPayload Take(Dictionary<string, VerificationPayload> files, string name, string kind) =>
        files.Remove(name, out var payload) && payload.Kind == kind ? payload :
            throw new InvalidDataException($"Missing publication evidence '{name}'.");

    private static XrplHeaderTrustDecision Decide(uint first, uint last, IReadOnlyList<EndpointEvidence> endpoints,
        IReadOnlyList<XrplHeaderObservation> observations) => endpoints.Any(endpoint => endpoint.ReplayFailure is not null)
        ? new("uncorroborated", "A retained endpoint trace could not be verified.")
        : XrplHeaderTrust.Assess(first, last, observations, XrplHeaderTrust.PublicQualification);

    private static string AssessCoverage(XrplHeaderTrustDecision trust, IEnumerable<EndpointEvidence> results)
    {
        var accounts = results.Where(result => result.Result.HasValue)
            .Select(result => result.Result!.Value.GetProperty("accounts")[0]).ToArray();
        var unresolved = accounts.Any(account => account.GetProperty("unresolved").GetArrayLength() != 0);
        var mismatch = accounts.Select(account => account.GetProperty("indexComparison")).Any(index =>
            index.GetProperty("missing").GetArrayLength() != 0 || index.GetProperty("unexpected").GetArrayLength() != 0);
        return XrplHeaderTrust.Coverage(trust, unresolved, mismatch);
    }

    private static async Task<EndpointEvidence> ReadEndpointAsync(XrplEvidenceReplay source, CancellationToken token,
        Action<XrplLedgerExperiment>? verified = null)
    {
        var attribution = Attribution(source.Endpoint);
        LedgerReplayCommand.ValidateModel(source.Manifest, reviewed: true);
        try
        {
            var result = await LedgerReplayCommand.ReplayAsync(source, reviewed: true, [], token, verified);
            var headers = source.Manifest.GetProperty("pinned").Deserialize<XrplExperimentLedger[]>(Json)
                ?? throw new InvalidDataException("Missing retained pinned headers.");
            return new(source.Endpoint, source.Session, attribution, "unqualified", headers, result, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException or XrplRpcException or IOException)
        {
            // Stable diagnostics reproduce from both missing disk files and missing archived entries.
            return new(source.Endpoint, source.Session, attribution, "unqualified", [], null, "Invalid or incomplete retained trace.");
        }
    }

    private static (DateTimeOffset Start, DateTimeOffset End) ObservationTimes(JsonElement report)
    {
        var start = report.GetProperty("started").GetDateTimeOffset().ToUniversalTime();
        var elapsed = report.GetProperty("metrics").GetProperty("elapsedSeconds").GetDouble();
        if (!double.IsFinite(elapsed) || elapsed is < 0 or > 120)
            throw new InvalidDataException("Invalid retained observation duration.");
        return (start, start.AddSeconds(elapsed));
    }

    private static string Attribution(string endpoint) => endpoint switch
    {
        XrplTestnetTransport.RippleEndpoint => "Ripple",
        XrplTestnetTransport.HoneyclusterEndpoint => "Honeycluster",
        XrplTestnetTransport.LabsEndpoint => "XRPL Labs",
        _ => throw new InvalidDataException("Unknown endpoint attribution.")
    };

    private static async Task<List<(string Name, byte[] Bytes)>> ReadToolchainAsync(CancellationToken token)
    {
        var paths = new[]
        {
            typeof(VerificationEvidenceCommand).Assembly.Location,
            typeof(XrplHeaderTrust).Assembly.Location,
            typeof(VerificationPublication).Assembly.Location,
            typeof(SqlVerificationStore).Assembly.Location,
            typeof(Avklare.Recon.Core.AccountId).Assembly.Location,
            Path.GetFullPath("tools/xrpl-codec/discovery.cjs"),
            Path.GetFullPath("tools/xrpl-codec/relevance.cjs"),
            Path.GetFullPath("tools/xrpl-codec/package-lock.json")
        };
        var files = new List<(string, byte[])>();
        var total = 0L;
        foreach (var path in paths)
        {
            await using var input = File.OpenRead(path);
            var length = input.Length;
            if (length is <= 0 or > MaxFileBytes || (total += length) > MaxToolBytes)
                throw new InvalidDataException("Replay tool artifacts exceed their byte budget.");
            var bytes = new byte[(int)length];
            await input.ReadExactlyAsync(bytes, token);
            if (await input.ReadAsync(new byte[1], token) != 0)
                throw new InvalidDataException("A replay tool artifact grew while being read.");
            files.Add(($"tools/{Path.GetFileName(path)}", bytes));
        }
        return files;
    }
}
