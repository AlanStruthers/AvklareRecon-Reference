using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Identity;
using Microsoft.Extensions.Logging.Abstractions;

namespace Avklare.Recon.Web.Portfolio;

internal sealed record ControlledFundingPlan(string Owner, Guid Epoch, Guid Wallet, Guid Create, Guid Fund)
{
    internal const long AmountDrops = 10_000_000;
    internal const string Amount = "10000000";

    internal void Validate()
    {
        Guid[] ids = [Epoch, Wallet, Create, Fund];
        if (string.IsNullOrWhiteSpace(Owner) || Owner.Length > 64 || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("Invalid C2 plan.");
    }
}

internal static class ControlledFundingCommand
{
    private const string Approval = "C2-OWNER-APPROVED-10000000";
    private const string Attempt = "mission-018c2-attempt.json";

    internal static bool Enabled(string? environment, string? approval, bool interactive) =>
        environment == "LocalValidation" && approval == Approval && interactive;

    public static async Task<int> RunAsync(string[] args)
    {
        string? Env(string name) => Environment.GetEnvironmentVariable(name);
        if (args is not ["--c2-managed-funding", "execute" or "observe"] ||
            !Enabled(Env("ASPNETCORE_ENVIRONMENT"), Env("AVKLARE_C2_APPROVAL"), !Console.IsInputRedirected && !Console.IsOutputRedirected))
        {
            Console.Error.WriteLine("C2 is disabled outside the explicitly approved private local operator command.");
            return 2;
        }

        string Required(string name) => Env(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException("C2 operator configuration is incomplete.");
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var start = args[1] == "execute";
            var owner = Required("AVKLARE_C2_OWNER_ID");
            var epoch = Guid.ParseExact(Required("AVKLARE_C2_EPOCH"), "D");
            using var privateDirectory = KeyStoragePolicy.OpenChecked(Required("AVKLARE_C2_PRIVATE_DIRECTORY"), Directory.GetCurrentDirectory());
            var path = Path.Combine(privateDirectory.Directory, Attempt);
            var plan = start
                ? new ControlledFundingPlan(owner, epoch, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())
                : ReadAttempt(path);
            plan.Validate();
            if (plan.Owner != owner || plan.Epoch != epoch)
                throw new InvalidDataException("C2 attempt does not match operator configuration.");
            var store = ControlledFundingStore.Open(Required("AVKLARE_C2_SQL"), new(owner, Required("AVKLARE_C2_OWNER_STAMP")));
            await store.CheckAsync(plan, start, stop.Token);

            // Observation restart never constructs a dispatch adapter or loads custody key material.
            if (!start)
            {
                var observer = LiveManagedFunding.CreateReadOnly();
                var recovery = Worker(store, epoch, null, null, null, observer);
                return Report(await new ControlledFundingRun(store, recovery.RunAsync, Pause).ObserveAsync(plan, stop.Token));
            }

            var node = Path.GetFullPath(Required("ManagedWallet__NodeExecutable"));
            var script = Path.GetFullPath(Required("ManagedWallet__GeneratorScript"));
            if (!Path.IsPathFullyQualified(Required("ManagedWallet__NodeExecutable")) ||
                !Path.IsPathFullyQualified(Required("ManagedWallet__GeneratorScript")) ||
                !File.Exists(node) || !File.Exists(script) || Path.GetFileName(script) != "generate.mjs" ||
                !File.Exists(Path.Combine(Path.GetDirectoryName(script)!, NodeManagedWalletGenerator.VerifierFileName)) ||
                !Directory.Exists(Path.Combine(Path.GetDirectoryName(script)!, "node_modules")))
                throw new InvalidOperationException("C2 requires the pinned managed wallet helpers.");
            var installation = Guid.ParseExact(Required("ManagedWallet__Installation"), "D");
            if (installation == Guid.Empty) throw new InvalidOperationException("C2 custody installation is missing.");
            using var protector = new ManagedKeyProtection(installation.ToString("D"),
                ManagedKeyProtection.RequireConfiguredKey(Env("AVKLARE_MANAGED_WALLET_KEY"), Required("ManagedWallet__ExpectedKeyFingerprint")));
            Console.WriteLine($"Confirm one 10 XRP Testnet attempt on {ControlledFundingStore.Target}.");
            Console.WriteLine($"Type {Approval} to proceed.");
            if (Console.ReadLine() != Approval) return 2;
            stop.Token.ThrowIfCancellationRequested();
            // A durable local marker precedes the first mutation. An existing or partial marker
            // closes the execute path, even if the database has no receipt or no wallet.
            WriteAttempt(path, plan);
            var adapter = LiveManagedFunding.CreateControlledDispatch();
            var worker = Worker(store, epoch, new NodeManagedWalletGenerator(node, script), protector, adapter, adapter);
            var run = new ControlledFundingRun(store, worker.RunAsync, Pause);
            return Report(await run.StartAsync(plan, stop.Token));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"C2 stopped ({ex.GetType().Name}). Preserve the attempt record. Use observation-only recovery after review.");
            return 1;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    internal static void WriteAttempt(string path, ControlledFundingPlan plan)
    {
        plan.Validate();
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        JsonSerializer.Serialize(file, plan);
        file.Flush(flushToDisk: true);
    }

    internal static ControlledFundingPlan ReadAttempt(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is 0 or > 4096) throw new InvalidDataException("The C2 attempt record is incomplete.");
        return JsonSerializer.Deserialize<ControlledFundingPlan>(file)
            ?? throw new InvalidDataException("The C2 attempt record is incomplete.");
    }

    private static ManagedWalletWorker Worker(ControlledFundingStore store, Guid epoch, IManagedWalletGenerator? generator,
        IManagedKeyProtector? protector, IManagedFundingTransport? transport, IManagedFundingObserver observer) =>
        new(store.Runtime, generator, protector, new(true, epoch, LiveManagedFunding.Generation, Live: true),
            transport, observer, NullLogger<ManagedWalletWorker>.Instance);

    private static Task Pause(TimeSpan interval, CancellationToken token) => Task.Delay(interval, token);

    private static int Report(ManagedOperation? result)
    {
        if (result is null)
        {
            Console.WriteLine("No funding intent. No dispatch or creation is permitted on restart.");
            return 1;
        }
        Console.WriteLine($"Wallet {result.WalletId:D}, funding operation {result.OperationId:D}.");
        Console.WriteLine($"State {result.State}. Receipt {result.Receipt ?? "Absent"}. Observation {result.Observation ?? "Absent"}.");
        if (result.Observation is "Observed" or "Attributable")
            Console.WriteLine($"Endpoint-attested credit {result.DeliveredDrops} drops. Sender fee {result.FeeDrops} drops. Attribution {(result.Observation == "Attributable" ? "matched" : "unresolved")}.");
        return result.State switch { "Done" => 0, "Unresolved" => 3, _ => 1 };
    }
}

internal sealed class ControlledFundingRun(IControlledFundingStore store,
    Func<ManagedJob, CancellationToken, Task> work, Func<TimeSpan, CancellationToken, Task> pause)
{
    internal async Task<ManagedOperation?> StartAsync(ControlledFundingPlan plan, CancellationToken token)
    {
        plan.Validate();
        // Repeat the preflight after operator confirmation and the durable local gate.
        await store.CheckAsync(plan, start: true, token);
        await store.ReserveAsync(plan, fund: false, token);
        await RunClaimAsync(plan, plan.Create, "Create", token);
        var created = (await store.ReadAsync(plan, token)).SingleOrDefault(row => row.OperationId == plan.Create);
        if (created is not { State: "Done", Version: 1, HasRetired: false, Live: false, Address: not null })
            throw new InvalidOperationException("The C2 request did not create a fresh wallet.");
        await store.ReserveAsync(plan, fund: true, token);
        await RunClaimAsync(plan, plan.Fund, "Fund", token);
        return await ObserveAsync(plan, token);
    }

    internal async Task<ManagedOperation?> ObserveAsync(ControlledFundingPlan plan, CancellationToken token)
    {
        plan.Validate();
        var row = await FundingAsync(plan, token);
        for (var pass = 0; pass < 2 && row?.State is "Awaiting" or "Dispatch" or "Observing"; pass++)
        {
            // A prior process that lost the POST acknowledgement needs the 15-second
            // permit lease to expire. Both branches invoke only an observation job.
            await pause(TimeSpan.FromSeconds(row!.State == "Dispatch" ? 16 : 6), token);
            var job = await store.ClaimAsync(plan, plan.Fund, observeOnly: true, token);
            if (job is null) return await FundingAsync(plan, token);
            await RunCheckedAsync(plan, job, plan.Fund, "Observe", token);
            row = await FundingAsync(plan, token);
        }
        return row;
    }

    private async Task<ManagedOperation?> FundingAsync(ControlledFundingPlan plan, CancellationToken token)
    {
        var row = (await store.ReadAsync(plan, token)).SingleOrDefault(result => result.OperationId == plan.Fund);
        if (row is not null && (!row.Live || row.WalletId != plan.Wallet))
            throw new InvalidOperationException("The C2 funding intent is outside the approved plan.");
        return row;
    }

    private async Task RunClaimAsync(ControlledFundingPlan plan, Guid operation, string expected, CancellationToken token)
    {
        var job = await store.ClaimAsync(plan, operation, observeOnly: false, token)
            ?? throw new InvalidOperationException("The C2 operation could not be claimed.");
        await RunCheckedAsync(plan, job, operation, expected, token);
    }

    private Task RunCheckedAsync(ControlledFundingPlan plan, ManagedJob job, Guid operation, string expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (job.OperationId != operation || job.OwnerId != plan.Owner || job.WalletId != plan.Wallet || job.Kind != expected ||
            (expected is "Fund" or "Observe") &&
            (job.Generation != LiveManagedFunding.Generation || job.AmountDrops != ControlledFundingPlan.Amount))
            throw new InvalidOperationException("The C2 claim does not match the approved operation.");
        return work(job, token);
    }
}
