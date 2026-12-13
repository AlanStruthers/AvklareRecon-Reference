using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Sources.Xrpl;

namespace Avklare.Recon.Cli;

internal static class LedgerExperimentCommand
{
    private const string Codec = "ripple-binary-codec@2.11.0";
    private const string RelevanceModel = "rippled/4a4fded2eba11427c48ce3f24d9c1aea5e7a9d17";
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> RunAsync(string endpoint, string account, uint first, uint last, string directory,
        CancellationToken token)
    {
        var script = Path.GetFullPath("tools/xrpl-codec/relevance.cjs");
        var lockfile = Path.Combine(Path.GetDirectoryName(script)!, "package-lock.json");
        var path = Path.Combine(Path.GetFullPath(directory), "xrpl-experiment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var responses = new List<object>();
        using var client = XrplTestnetTransport.CreateClient();
        var experiment = new XrplLedgerExperiment(client, endpoint, (label, raw) =>
        {
            var name = $"{responses.Count + 1:D3}-{label}.json";
            var bytes = Encoding.UTF8.GetBytes(raw);
            WriteNew(Path.Combine(path, name), bytes);
            responses.Add(new { name, bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                observedAtUtc = DateTimeOffset.UtcNow });
        });
        var started = DateTimeOffset.UtcNow;
        XrplExperimentComparison? comparison = null;
        string? failure = null;
        var exit = 0;
        try
        {
            comparison = await experiment.RunAsync(account, first, last,
                (address, blobs, deadline) => ClassifyAsync(script, address, blobs, deadline), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            failure = "Cancelled.";
            exit = 130;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException or
            HttpRequestException or TimeoutException or XrplRpcException or IOException or System.ComponentModel.Win32Exception)
        {
            failure = ex.Message;
            exit = 6;
        }

        var elapsedSeconds = experiment.Elapsed.TotalSeconds;
        var report = new
        {
            experiment = "xrpl-testnet-independent-ledger-v1",
            started, endpoint, networkId = 1, experiment.Session, account, first, last,
            codec = Codec, relevanceModel = RelevanceModel,
            relevanceScriptSha256 = FileHash(script), dependencyLockSha256 = FileHash(lockfile),
            outcome = failure is null ? "Completed" : "Interrupted",
            independentEnumeration = experiment.EnumerationComplete && experiment.BoundariesRechecked ? "Complete" : "Unresolved",
            transactionTree = experiment.EnumerationComplete && experiment.BoundariesRechecked ? "MatchesEndpointHeaders" : "Unresolved",
            accountRelevance = comparison is not null && experiment.Unresolved.Length == 0 ? "ResolvedForReviewedModel" : "Unresolved",
            balanceAgreement = "NotAssessed",
            experiment.BoundariesRechecked, experiment.Pinned, experiment.MatchedRoots,
            experiment.Relevant, experiment.Unresolved, experiment.Indexed, comparison, failure,
            metrics = new
            {
                elapsedSeconds, responseBytes = experiment.ResponseBytes, rpcAttempts = experiment.RpcAttempts,
                transactions = experiment.TransactionCount,
                transactionsPerSecond = elapsedSeconds > 0 ? experiment.TransactionCount / elapsedSeconds : 0,
                responseBytesPerSecond = elapsedSeconds > 0 ? experiment.ResponseBytes / elapsedSeconds : 0
            },
            responses
        };
        var reportBytes = JsonSerializer.SerializeToUtf8Bytes(report, Output);
        WriteNew(Path.Combine(path, "report.json"), reportBytes);
        Console.WriteLine($"evidence={path}");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            report.experiment, report.endpoint, report.account, report.first, report.last, report.outcome,
            report.independentEnumeration, report.transactionTree, report.accountRelevance, report.balanceAgreement,
            relevantCount = report.Relevant.Length, unresolvedCount = report.Unresolved.Length, indexedCount = report.Indexed.Length,
            report.comparison, report.failure, report.metrics
        }, Output));
        return exit;
    }

    internal static Task<XrplExperimentRelevance[]> ClassifyAsync(string script, string account,
        IReadOnlyList<string> blobs, CancellationToken token) =>
        RunCodecAsync<XrplExperimentRelevance[]>(script, new { account, blobs }, token);

    internal static async Task<T> RunCodecAsync<T>(string script, object input, CancellationToken token) where T : class
    {
        if (!File.Exists(script))
            throw new InvalidDataException("Run the experiment from the repository root with the pinned XRPL codec installed.");
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment.Remove("NODE_OPTIONS");
        start.Environment.Remove("NODE_PATH");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start) ?? throw new InvalidDataException("Could not start the XRPL codec.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, input, cancellationToken: token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidDataException("The pinned XRPL codec failed. Run npm ci in tools/xrpl-codec. " + await errors);
            return JsonSerializer.Deserialize<T>(await output, Output)
                ?? throw new InvalidDataException("The XRPL codec returned no classification.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static void WriteNew(string path, byte[] content)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        file.Write(content);
    }

    private static string? FileHash(string path) => File.Exists(path)
        ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        : null;
}
