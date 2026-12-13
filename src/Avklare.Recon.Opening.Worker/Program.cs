using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Avklare.Recon.Opening.Worker <worker-authorization.json> <offline-capture.json>. Claims at most one durable job; never performs HTTP.");
    return 2;
}
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    static async Task<T> Read<T>(string path, long maximum, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 || file.Length > maximum) throw new InvalidDataException("Offline input limit.");
        return await JsonSerializer.DeserializeAsync<T>(file, cancellationToken: token) ?? throw new InvalidDataException("Offline input missing.");
    }
    var authorization = await Read<IdentityAuthorization>(args[0], 8192, stop.Token);
    // Only existing local mission targets are executable in this offline validation release.
    if (!authorization.LocalValidation) throw new InvalidDataException("Hosted worker execution requires separate review.");
    var capture = await Read<OfflineOpeningCapture>(args[1], 24 * 1024 * 1024, stop.Token);
    var transport = new OfflineOpeningTransport(capture);
    var connection = Environment.GetEnvironmentVariable("AVKLARE_OPENING_WORKER_SQL") ?? throw new InvalidDataException("Worker SQL configuration missing.");
    var database = new OpeningDatabase(connection, authorization, worker: true);
    var worked = await new OpeningWorker(new SqlOpeningWork(database), new XrplOpeningReader(transport.Endpoint), transport).RunOnceAsync(Guid.NewGuid(), stop.Token);
    Console.WriteLine(worked ? "One durable offline job processed; inspect its owner-scoped receipt." : "No runnable job; a stale reservation may have been terminalized.");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("Offline worker stopped safely (" + e.GetType().Name + "). Inspect the durable reservation and fencing state before recovery.");
    return 1;
}
