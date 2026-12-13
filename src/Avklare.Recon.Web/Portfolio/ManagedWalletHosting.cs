using System.Globalization;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Demonstration;
using Avklare.Recon.Web.Identity;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Portfolio;

internal sealed record ManagedWalletSettings(bool Enabled, Guid? FundingEpoch, string? Generation, bool Live = false,
    bool GuidedDemo = false);

internal static class ManagedWalletHosting
{
    public static void AddManagedWallets(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        if (configuration.GetValue<bool>("ManagedWallet:LiveFundingEnabled"))
            throw new InvalidOperationException("Live faucet dispatch requires separate C2 authorization.");
        var enabled = configuration.GetValue<bool>("ManagedWallet:Enabled");
        var funding = configuration.GetValue<bool>("ManagedWallet:FundingEnabled");
        var guided = configuration.GetValue<bool>("ManagedWallet:GuidedDemoEnabled");
        builder.Services.AddSingleton<IManagedWalletOperations>(sp => sp.GetRequiredService<ManagedWalletDatabase>());
        if (guided && (!enabled || !funding))
            throw new InvalidOperationException("The guided demonstration requires managed wallets and authorized offline funding.");
        if (!enabled)
        {
            if (funding) throw new InvalidOperationException("Managed wallet funding requires the managed capability.");
            builder.Services.AddSingleton(new ManagedWalletSettings(false, null, null));
            return;
        }

        string Required(string key) => configuration[key] is { Length: > 0 } value
            ? value : throw new InvalidOperationException("Managed wallet configuration is incomplete.");
        static string ExistingPath(string path) => Path.IsPathFullyQualified(path) && File.Exists(path)
            ? path : throw new InvalidOperationException("Managed wallet requires an operator-provisioned file.");

        var installation = Guid.Parse(Required("ManagedWallet:Installation")).ToString("D");
        var node = ExistingPath(Required("ManagedWallet:NodeExecutable"));
        var script = ExistingPath(Required("ManagedWallet:GeneratorScript"));
        var scriptDirectory = Path.GetDirectoryName(script)!;
        if (Path.GetFileName(script) != "generate.mjs" ||
            !File.Exists(Path.Combine(scriptDirectory, NodeManagedWalletGenerator.VerifierFileName)) ||
            !Directory.Exists(Path.Combine(scriptDirectory, "node_modules")))
            throw new InvalidOperationException("Managed wallet requires both pinned identity helpers and dependencies.");

        Guid? epoch = null;
        string? generation = null;
        OfflineManagedFunding? offline = null;
        if (funding)
        {
            epoch = Guid.Parse(Required("ManagedWallet:FundingEpoch"));
            generation = Required("ManagedWallet:Generation");
            if (epoch == Guid.Empty) throw new InvalidOperationException("Managed funding epoch required.");
            offline = OfflineManagedFunding.Load(ExistingPath(Required("ManagedWallet:OfflineFixture")));
            if (!offline.MatchesGeneration(generation))
                throw new InvalidOperationException("Managed funding fixture generation does not match the installation.");
        }

        var database = new ManagedWalletDatabase(Required("ManagedWallet:Sql"), new IdentityAuthorization(
            Required("ManagedWallet:Endpoint"), Required("ManagedWallet:Server"), Required("ManagedWallet:Database"),
            Required("ManagedWallet:Principal"), Required("ManagedWallet:ReleaseHash"), configuration.GetValue<bool>("Identity:LocalValidation")));
        var key = ManagedKeyProtection.RequireConfiguredKey(Environment.GetEnvironmentVariable("AVKLARE_MANAGED_WALLET_KEY"),
            Required("ManagedWallet:ExpectedKeyFingerprint"));
        builder.Services.AddSingleton(new ManagedWalletSettings(true, epoch, generation, GuidedDemo: guided));
        builder.Services.AddSingleton(database);
        if (guided)
        {
            builder.Services.AddSingleton<IGuidedDemoStore>(sp => sp.GetRequiredService<ManagedWalletDatabase>());
            builder.Services.AddScoped<GuidedDemo>();
        }
        builder.Services.AddSingleton<IManagedKeyProtector>(_ => new ManagedKeyProtection(installation, key));
        builder.Services.AddSingleton<IManagedWalletGenerator>(new NodeManagedWalletGenerator(node, script));
        builder.Services.AddHostedService(sp => new ManagedWalletWorker(database,
            sp.GetRequiredService<IManagedWalletGenerator>(), sp.GetRequiredService<IManagedKeyProtector>(),
            sp.GetRequiredService<ManagedWalletSettings>(), offline, offline, sp.GetRequiredService<ILogger<ManagedWalletWorker>>()));
    }

    public static void MapManagedWallets(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<ManagedWalletSettings>().Enabled) return;
        app.MapPost("/wallets/managed/change", async (HttpContext http, PortfolioSession session, IManagedWalletOperations database,
            ManagedWalletSettings settings) =>
        {
            if (!session.CanWrite) return Results.Forbid();
            try
            {
                var form = await http.Request.ReadFormAsync(http.RequestAborted);
                string[] keys = ["__RequestVerificationToken", "Action", "OperationId", "WalletId", "Version", "Label"];
                if (form.Keys.Except(keys, StringComparer.Ordinal).Any() || form.Any(entry => entry.Value.Count != 1))
                    return Results.BadRequest("Invalid managed wallet request.");
                var action = form["Action"].ToString();
                var operation = Guid.Parse(form["OperationId"].ToString());
                var wallet = Guid.Parse(form["WalletId"].ToString());
                if (action == "Create" && !form.ContainsKey("Version"))
                    await database.ReserveAsync(session.Actor, action, operation, wallet, null, form["Label"].ToString().Trim(),
                        null, http.RequestAborted);
                else if (action == "Fund" && settings.FundingEpoch is not null && !form.ContainsKey("Label"))
                    await database.ReserveAsync(session.Actor, action, operation, wallet,
                        long.Parse(form["Version"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture),
                        null, settings.FundingEpoch, http.RequestAborted);
                else return Results.BadRequest("Managed wallet action unavailable.");
                return Results.LocalRedirect("/wallets/managed");
            }
            catch (SqlException e) when (e.Number is >= 51800 and <= 52099)
            {
                return Results.BadRequest("Managed wallet request refused. Check your current wallet revision and capacity.");
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
            {
                return Results.BadRequest("Invalid managed wallet request.");
            }
        }).RequireAuthorization(AccessPolicies.Active);
    }
}
