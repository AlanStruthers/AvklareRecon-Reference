using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Sources.Xrpl;

namespace Avklare.Recon.Cli;

internal static class LedgerReplayCommand
{
    private const string OriginalScript = "310BE87893279DAC94BA2111F07CE51D736598CA4D2D8EBBD69760BA019E4193";
    internal const string OriginalLock = "BB66DFBF1602E9108D66B25B121E5CC2CEC9F019298747A4BADC5C19A6A65CA9";
    internal const string ReviewedModel = XrplEvidenceReplay.OriginalModel + ":account-discovery-v3";
    internal const string ReviewedScript = "A70A8BB30D78C290C8B95AF97F1CE035600EC8851185AAFAE7AAEF585767C9FF";
    private const string CodecVersion = "2.11.0";
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Discovery(string[] Accounts, string[] Reasons)
    {
        public XrplExperimentRelevance Select(string account) => Accounts.Contains(account, StringComparer.Ordinal)
            ? new(true, null)
            : Reasons.Length == 0 ? new(false, null) : new(null, string.Join("; ", Reasons));
    }

    private sealed record Discoveries(string Model, string Version, Discovery[] Records);

    public static async Task<int> RunAsync(string directory, bool reviewed, string[] monitored, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(XrplTestnetSession.RunTimeout);
        try
        {
            using var evidence = await XrplEvidenceReplay.OpenAsync(directory, deadline.Token);
            var result = await ReplayAsync(evidence, reviewed, monitored, deadline.Token);
            Console.WriteLine(JsonSerializer.Serialize(result, Output));
            return 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            Console.Error.WriteLine("Offline replay exceeded its 120-second deadline.");
            return 6;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException or JsonException or
            KeyNotFoundException or IOException or UnauthorizedAccessException or XrplRpcException or
            System.ComponentModel.Win32Exception or TimeoutException)
        {
            Console.Error.WriteLine($"Offline replay rejected: {ex.Message}");
            return 6;
        }
    }

    internal static async Task<JsonElement> ReplayAsync(XrplEvidenceReplay evidence, bool reviewed, string[] monitored,
        CancellationToken token, Action<XrplLedgerExperiment>? verified = null)
    {
        var accounts = monitored.Prepend(evidence.Account).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var account in accounts)
            XrplTestnetSession.ValidateScope(account, "XRP", null, evidence.First, evidence.Last);
        var manifest = evidence.Manifest;
        var (script, legacy) = ValidateModel(manifest, reviewed);

        using var client = new HttpClient(evidence, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var experiment = new XrplLedgerExperiment(client, evidence.Endpoint, (_, _) => { });
        Discovery[] discoveries = [];
        var comparison = await experiment.RunAsync(evidence.Account, evidence.First, evidence.Last,
            async (account, blobs, ct) =>
            {
                if (!reviewed)
                    return await LedgerExperimentCommand.ClassifyAsync(script, account, blobs, ct);
                var decoded = await LedgerExperimentCommand.RunCodecAsync<Discoveries>(script, new { blobs }, ct);
                if (decoded.Model != ReviewedModel || decoded.Version != CodecVersion || decoded.Records.Length != blobs.Count)
                    throw new InvalidDataException("The codec returned an incompatible discovery model or record count.");
                discoveries = decoded.Records;
                return discoveries.Select(result => result.Select(account)).ToArray();
            }, token);
        evidence.RequireExhausted();
        Match(manifest, "boundariesRechecked", experiment.BoundariesRechecked);
        Match(manifest, "independentEnumeration", "Complete");
        Match(manifest, "transactionTree", "MatchesEndpointHeaders");
        Match(manifest, "balanceAgreement", "NotAssessed");
        Match(manifest, "pinned", experiment.Pinned);
        Match(manifest, "matchedRoots", experiment.MatchedRoots);
        Match(manifest, "indexed", experiment.Indexed);
        if (!reviewed)
        {
            Match(manifest, "relevant", experiment.Relevant);
            Match(manifest, "unresolved", experiment.Unresolved);
            Match(manifest, "comparison", comparison);
            Match(manifest, "accountRelevance", experiment.Unresolved.Length == 0 ? "ResolvedForReviewedModel" : "Unresolved");
        }

        var perAccount = accounts.Select(account =>
        {
            var retained = account == evidence.Account;
            var selected = retained ? [] : experiment.AuthenticatedRecords
                .Select((record, index) => (record, result: discoveries[index].Select(account))).ToArray();
            var relevant = retained ? experiment.Relevant : selected.Where(item => item.result.Relevant == true)
                .Select(item => item.record).ToArray();
            var unresolved = retained ? experiment.Unresolved : selected.Where(item => item.result.Relevant is null)
                .Select(item => new XrplExperimentUnresolved(item.record, item.result.Reason)).ToArray();
            return new
            {
                account, relevant, unresolved,
                accountRelevance = unresolved.Length == 0 ? "ResolvedForSelectedModel" : "Unresolved",
                indexEvidence = retained ? "RetainedAccountIndex" : "UnavailableForAdditionalAccount",
                indexComparison = retained ? comparison : null
            };
        }).ToArray();
        verified?.Invoke(experiment);
        return JsonSerializer.SerializeToElement(new
        {
            outcome = "CompletedOfflineReplay", evidence.Session, evidence.Endpoint, evidence.First, evidence.Last,
            evidence.EndpointBuilds,
            originalProvenance = legacy ? "LegacyModelDeclaredWithoutBuildFingerprints" : "RecordedFingerprintsMatch",
            codec = XrplEvidenceReplay.Codec, model = reviewed ? ReviewedModel : XrplEvidenceReplay.OriginalModel,
            classifierSha256 = reviewed ? ReviewedScript : OriginalScript, dependencyLockSha256 = OriginalLock,
            transactionTree = "MatchesRetainedHeaders", balanceAgreement = "NotAssessed",
            experiment.TransactionCount, ledgerRoots = experiment.MatchedRoots,
            originalConclusionsReproduced = reviewed ? (bool?)null : true,
            uncertainMetadata = reviewed ? experiment.AuthenticatedRecords
                .Select((record, index) => new { record, reasons = discoveries[index].Reasons })
                .Where(item => item.reasons.Length != 0).ToArray() : null,
            accounts = perAccount
        }, Output);
    }

    internal static (string Script, bool Legacy) ValidateModel(JsonElement manifest, bool reviewed)
    {
        var project = Path.GetFullPath("tools/xrpl-codec");
        var original = Path.Combine(project, "relevance.cjs");
        var script = reviewed ? Path.Combine(project, "discovery.cjs") : original;
        var legacy = CheckVersions(manifest, original, Path.Combine(project, "package-lock.json"), project);
        if (reviewed && Hash(new UTF8Encoding(false, true).GetString(File.ReadAllBytes(script))
                .Replace("\r\n", "\n", StringComparison.Ordinal)) != ReviewedScript)
            throw new InvalidDataException($"The reviewed classifier fingerprint does not match {ReviewedModel}.");
        return (script, legacy);
    }

    private static bool CheckVersions(JsonElement manifest, string script, string lockfile, string project)
    {
        using var installed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project,
            "node_modules/ripple-binary-codec/package.json")));
        if (installed.RootElement.GetProperty("version").GetString() != CodecVersion ||
            CanonicalHash(script) != OriginalScript || CanonicalHash(lockfile) != OriginalLock)
            throw new InvalidDataException("Replay requires the frozen Mission 010 classifier and locked codec installation.");
        var hasScript = manifest.TryGetProperty("relevanceScriptSha256", out var recordedScript);
        var hasLock = manifest.TryGetProperty("dependencyLockSha256", out var recordedLock);
        if (!hasScript && !hasLock)
            return true;
        if (!hasScript || !hasLock || !MatchesFingerprint(recordedScript, script) || !MatchesFingerprint(recordedLock, lockfile))
            throw new InvalidDataException("The recorded classifier or dependency fingerprint is incompatible.");
        return false;
    }

    private static string CanonicalHash(string path) => Hash(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal));

    private static bool MatchesFingerprint(JsonElement property, string path)
    {
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        return property.ValueKind == JsonValueKind.String &&
            (property.GetString() == Hash(text) || property.GetString() == Hash(text.Replace("\n", "\r\n", StringComparison.Ordinal)));
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void Match<T>(JsonElement manifest, string key, T value)
    {
        if (!manifest.TryGetProperty(key, out var recorded) ||
            !JsonElement.DeepEquals(recorded, JsonSerializer.SerializeToElement(value, Output)))
            throw new InvalidDataException($"Retained manifest conclusion for '{key}' differs from the recomputed result.");
    }
}
