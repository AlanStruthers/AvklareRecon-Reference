using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Portfolio;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    private const string ManagedPrincipal = "Mission018ManagedRuntime";
    private static readonly string FundingHead = new('A', 64);
    private static readonly string FundingHash = new('B', 64);
    private static readonly string FundingLedger = new('C', 64);

    private sealed record FundingPolicy(string? Generation, Guid? FundingEpoch, long? AmountDrops, string WalletFloorUtc);

    private static Task<FundingPolicy> ReadFundingPolicy(SqlConnection admin) => admin.QuerySingleAsync<FundingPolicy>(
        "SELECT Generation,FundingEpoch,AmountDrops,CONVERT(varchar(33),WalletFloorUtc,126) WalletFloorUtc FROM managed.Policy WHERE Id=1");

    private static Task RestoreFundingPolicy(SqlConnection admin, FundingPolicy prior) => admin.ExecuteAsync("""
        UPDATE managed.Policy SET Generation=@Generation,FundingEpoch=@FundingEpoch,AmountDrops=@AmountDrops,
            WalletFloorUtc=CONVERT(datetime2(7),@WalletFloorUtc,126) WHERE Id=1
        """, prior);

    private static ManagedWalletDatabase ManagedStore() => new(
        SqlFoundation.TestConnection(SqlFoundation.WebDatabase),
        new("ALGIEBA", "ALGIEBA", SqlFoundation.WebDatabase, ManagedPrincipal, SqlFoundation.Manifest.ReleaseHash(SqlFoundation.ReleaseVersion(SqlFoundation.WebDatabase)), true),
        async (connection, token) => await connection.ExecuteAsync(new CommandDefinition(
            "EXECUTE AS USER='Mission018ManagedRuntime'", cancellationToken: token)));

    private static async Task<ManagedJob> Claim(ManagedWalletDatabase store, Guid operation, Guid? epoch = null)
    {
        // Find the operation even if an older validation lease expired before the current run.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var job = await store.ClaimAsync(epoch, default);
            if (job is null) break;
            if (job.OperationId == operation) return job;
        }
        throw new InvalidOperationException("Expected managed job was not claimable.");
    }

    private static async Task<ManagedJob> LeaseFixture(Guid operation)
    {
        // Browser and concurrent fixture tests exercise committed writes. Lease only their own
        // reservation so the global claim sweep cannot persist recovery of older test records.
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        return await admin.QuerySingleAsync<ManagedJob>("""
            UPDATE managed.Operation SET State='Leased',Fence=1,Claims=1,LeaseUtc=DATEADD(second,130,SYSUTCDATETIME())
            OUTPUT inserted.OperationId,inserted.WalletId,inserted.OwnerId,inserted.Kind,inserted.Fence,
                inserted.Address,inserted.Generation,inserted.AnchorIndex,inserted.AnchorHash,
                CONVERT(varchar(20),inserted.AmountDrops) AmountDrops,CAST(NULL AS varchar(64)) AcknowledgedHash
            WHERE OperationId=@operation AND State='Queued' AND Fence=0 AND Claims=0 AND DispatchedUtc IS NULL;
            """, new { operation });
    }

    private static async Task CommitFixture(ManagedWalletDatabase store, ManagedJob job, string address)
    {
        using var protector = new ManagedKeyProtection("test-installation", RandomNumberGenerator.GetBytes(32));
        var envelope = protector.Seal(new(job.OwnerId, job.WalletId, address), "deterministic disposable secret fixture"u8);
        await store.WorkAsync(job, "Commit", new { Address = address, Envelope = envelope }, default);
    }

    [Fact]
    public async Task ManagedCustodyPreservesOwnerAuthority()
    {
        var owner = await Actor();
        var other = await Actor("Administrator");
        var viewer = await Actor("Viewer");
        var managed = ManagedStore();
        var portfolio = Store();
        await portfolio.ExecuteAsync(owner, Register(NewAddress()));
        await portfolio.ExecuteAsync(owner, Register(NewAddress()));

        var operation = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        var write = managed.ReserveAsync(owner, "Create", operation, wallet, null, "Managed fixture", null, default);
        await write;
        await managed.ReserveAsync(owner, "Create", operation, wallet, null, "Managed fixture", null, default);
        await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(owner, "Create", operation, wallet, null, "Changed", null, default));
        await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(viewer, "Create", Guid.NewGuid(), Guid.NewGuid(), null, "Viewer", null, default));
        await Assert.ThrowsAsync<SqlException>(() => portfolio.ExecuteAsync(owner, Register(NewAddress())));
        Assert.Empty(await managed.ReadAsync(other, wallet, default));
        await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(owner with { SessionStamp = "revoked" },
            "Create", Guid.NewGuid(), Guid.NewGuid(), null, "Revoked", null, default));

        var create = await LeaseFixture(operation);
        var address = NewAddress();
        await CommitFixture(managed, create, address);
        await Assert.ThrowsAsync<SqlException>(() => CommitFixture(managed, create, address));
        Assert.Equal(address, Assert.Single(await portfolio.ReadAsync(owner, wallet)).Address);
        Assert.Equal("Done", Assert.Single(await managed.ReadAsync(owner, wallet, default)).State);
    }

    [Fact]
    public async Task ManagedRetirementPermanentlyDisablesFirstFundingAndStaleDispatch()
    {
        var owner = await Actor();
        var other = await Actor("Administrator");
        var viewer = await Actor("Viewer");
        var managed = ManagedStore();
        var portfolio = Store();
        var wallet = Guid.NewGuid();
        var create = Guid.NewGuid();
        var address = NewAddress();
        const string label = "Retirement fixture";
        await managed.ReserveAsync(owner, "Create", create, wallet, null, label, null, default);
        await CommitFixture(managed, await LeaseFixture(create), address);
        var original = Assert.Single(await portfolio.ReadAsync(owner, wallet));
        WalletCommand Change(string action, long version) =>
            new(Guid.NewGuid(), action, wallet, version, address, label, original.OpeningDate, []);

        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var priorPolicy = await ReadFundingPolicy(admin);
        var epoch = Guid.NewGuid();
        var generation = "retirement-" + epoch.ToString("N");
        await admin.ExecuteAsync("EXEC managed.ConfigureFunding @generation,@epoch,100", new { generation, epoch });
        try
        {
            var stale = Guid.NewGuid();
            await managed.ReserveAsync(owner, "Fund", stale, wallet, original.Version, null, epoch, default);
            var leased = await LeaseFixture(stale);
            var permit = new { Epoch = epoch, Generation = generation, AnchorIndex = 100L, AnchorHash = FundingHead };

            await Assert.ThrowsAsync<SqlException>(() => portfolio.ExecuteAsync(other, Change("Retire", original.Version)));
            await Assert.ThrowsAsync<SqlException>(() => portfolio.ExecuteAsync(viewer, Change("Retire", original.Version)));
            var retired = await portfolio.ExecuteAsync(owner, Change("Retire", original.Version));
            await Assert.ThrowsAsync<SqlException>(() => managed.WorkAsync(leased, "Permit", permit, default));
            await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(owner, "Fund", Guid.NewGuid(), wallet, retired.Version, null, epoch, default));

            var reactivated = await portfolio.ExecuteAsync(owner, Change("Reactivate", retired.Version));
            Assert.Equal("Pending", reactivated.State);
            Assert.Equal(original.Address, reactivated.Address);
            Assert.Equal(original.Balances, reactivated.Balances);
            Assert.Equal(original.BoundaryStatus, reactivated.BoundaryStatus);
            Assert.Equal(new[] { "Register", "Retire", "Reactivate" },
                (await portfolio.RevisionsAsync(owner, wallet)).Select(r => r.Action));
            Assert.All(await managed.ReadAsync(owner, wallet, default), row => Assert.True(row.HasRetired));
            Assert.Empty(await managed.ReadAsync(other, wallet, default));
            await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(other, "Fund", Guid.NewGuid(), wallet, reactivated.Version, null, epoch, default));
            await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(viewer, "Fund", Guid.NewGuid(), wallet, reactivated.Version, null, epoch, default));

            await managed.ReserveAsync(owner, "Fund", stale, wallet, original.Version, null, epoch, default);
            await Assert.ThrowsAsync<SqlException>(() => managed.WorkAsync(leased, "Permit", permit, default));

            // Refresh only the validation intent's version to isolate the independent history check at dispatch.
            await admin.ExecuteAsync("UPDATE managed.Operation SET Version=@Version WHERE OperationId=@stale",
                new { reactivated.Version, stale });
            await Assert.ThrowsAsync<SqlException>(() => managed.WorkAsync(leased, "Permit", permit, default));
            await managed.WorkAsync(leased, "Refuse", null, default);
            await Assert.ThrowsAsync<SqlException>(() => managed.ReserveAsync(owner, "Fund", Guid.NewGuid(), wallet, reactivated.Version, null, epoch, default));
            Assert.Equal(0, await admin.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM managed.Operation WHERE WalletId=@wallet AND DispatchedUtc IS NOT NULL", new { wallet }));
        }
        finally
        {
            await RestoreFundingPolicy(admin, priorPolicy);
        }
    }

    [Fact]
    public async Task ManagedReservationCompetesForTheLastPortfolioSlotAndCommitRechecksRevocation()
    {
        var owner = await Actor();
        var managed = ManagedStore();
        var portfolio = Store();
        await portfolio.ExecuteAsync(owner, Register(NewAddress()));
        await portfolio.ExecuteAsync(owner, Register(NewAddress()));
        var operation = Guid.NewGuid();
        var wallet = Guid.NewGuid();

        static async Task<bool> Attempt(Func<Task> action)
        {
            try { await action(); return true; }
            catch (SqlException ex) when (ex.Number is 52001 or 51807) { return false; }
        }

        var admitted = await Task.WhenAll(
            Attempt(() => managed.ReserveAsync(owner, "Create", operation, wallet, null, "Race fixture", null, default)),
            Attempt(() => portfolio.ExecuteAsync(owner, Register(NewAddress()))));
        Assert.Single(admitted, result => result);
        if (admitted[0])
            await managed.WorkAsync(await LeaseFixture(operation), "Refuse", null, default);

        var revoked = await Actor();
        await managed.ReserveAsync(revoked, "Create", operation = Guid.NewGuid(), wallet = Guid.NewGuid(), null, "Revocation fixture", null, default);
        var pending = await LeaseFixture(operation);
        using var scope = fixture.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Identity.ApplicationUser>>();
        Assert.True((await users.UpdateSecurityStampAsync((await users.FindByIdAsync(revoked.UserId))!)).Succeeded);
        await Assert.ThrowsAsync<SqlException>(() => CommitFixture(managed, pending, NewAddress()));
        await managed.WorkAsync(pending, "Refuse", null, default);
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM portfolio.Wallet WHERE WalletId=@wallet", new { wallet }));
    }

    [Fact]
    public async Task ManagedRuntimeCannotReadCiphertextOrModifyDatabaseObjects()
    {
        await using var connection = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await connection.ExecuteAsync("EXECUTE AS USER='Mission018ManagedRuntime'");
        try
        {
            foreach (var sql in new[]
            {
                "SELECT Envelope FROM managed.Wallet", "SELECT * FROM managed.Operation", "UPDATE managed.Policy SET AmountDrops=1",
                "EXEC managed.ConfigureFunding", "CREATE TABLE managed.Forbidden(Id int)",
                "SELECT * FROM capture.Network", "SELECT * FROM [identity].AspNetUsers", "SELECT * FROM statement.Snapshot"
            })
                await Assert.ThrowsAsync<SqlException>(() => connection.ExecuteAsync(sql));
        }
        finally { await connection.ExecuteAsync("REVERT"); }
    }

    [Fact]
    public async Task ManagedWalletDesktopAndMobileFormsRespectOwnerAndAntiforgery()
    {
        var actor = await Actor();
        var viewer = await Actor("Viewer");
        using var app = fixture.Factory.WithWebHostBuilder(builder=>builder.ConfigureServices(services =>
        {
            services.RemoveAll<ManagedWalletSettings>();
            services.AddSingleton(new ManagedWalletSettings(true, null, null));
            services.AddSingleton(ManagedStore());
        }));
        using var scope = fixture.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Identity.ApplicationUser>>();
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await HttpSecurityTests.Login(client, (await users.FindByIdAsync(actor.UserId))!.UserName!);
        const string path = "/wallets/managed";
        using var invalid = await client.PostAsync(path + "/change", new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Headless = true, ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe"
        });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 1000 } });
        await page.RouteAsync("**/*", async route =>
        {
            if (new Uri(route.Request.Url).Host != "localhost") { await route.AbortAsync(); return; }
            using var response = await client.GetAsync(route.Request.Url);
            var headers = response.Headers.Concat(response.Content.Headers)
                .Where(h=>h.Key is not ("Set-Cookie" or "Content-Length" or "Transfer-Encoding"))
                .ToDictionary(h=>h.Key,h=>string.Join(",",h.Value),StringComparer.OrdinalIgnoreCase);
            await route.FulfillAsync(new() { Status = (int)response.StatusCode, Headers = headers, BodyBytes = await response.Content.ReadAsByteArrayAsync() });
        });
        await page.GotoAsync("https://localhost" + path);
        await page.GetByRole(AriaRole.Button, new() { Name = "Request wallet" }).WaitForAsync();
        var form = new Dictionary<string, string>
        {
            ["Label"] = "Disposable browser wallet",
            ["Action"] = "Create"
        };
        foreach (var field in new[] { "__RequestVerificationToken", "OperationId", "WalletId" })
            form[field] = await page.Locator($"form[action='{path}/change'] input[name='{field}']").InputValueAsync();
        using var submitted = await client.PostAsync(path + "/change", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);

        var store = ManagedStore();
        var creation = await LeaseFixture(Guid.Parse(form["OperationId"]));
        var project = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(project.FullName, "AvklareRecon.slnx")))
            project = project.Parent ?? throw new InvalidOperationException("Managed wallet fixture project not found.");
        var generator = new NodeManagedWalletGenerator(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "nodejs", "node.exe"), Path.Combine(project.FullName, "tools", "managed-wallet", "generate.mjs"));
        var backupKey = RandomNumberGenerator.GetBytes(32);
        using var protector = new ManagedKeyProtection("browser-fixture", backupKey.ToArray());
        var worker = new ManagedWalletWorker(store, generator, protector, new(true, null, null), null, null,
            NullLogger<ManagedWalletWorker>.Instance);
        await worker.RunAsync(creation, default);
        var wallet = Assert.Single(await Store().ReadAsync(actor, creation.WalletId));
        await page.GotoAsync("https://localhost" + path);
        await page.GetByRole(AriaRole.Link, new() { Name = wallet.Address, Exact = true }).WaitForAsync();
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var envelope = await admin.QuerySingleAsync<byte[]>("SELECT Envelope FROM managed.Wallet WHERE WalletId=@WalletId", new { wallet.WalletId });
        using var restored = new ManagedKeyProtection("browser-fixture", backupKey);
        var recovered = restored.Open(new(actor.UserId, wallet.WalletId, wallet.Address), envelope);
        try
        {
            Assert.True(recovered.AsSpan().StartsWith("sEd"u8));
            var content = await page.Locator("main").InnerTextAsync();
            Assert.False(content.Contains(Encoding.ASCII.GetString(recovered), StringComparison.Ordinal), "Wallet secret reached the browser.");
        }
        finally { CryptographicOperations.ZeroMemory(recovered); }
        var screenshots = Path.Combine(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")!, "screenshots");
        Directory.CreateDirectory(screenshots);
        await page.ScreenshotAsync(new() { Path = Path.Combine(screenshots, "managed-desktop.png"), FullPage = true });
        await page.SetViewportSizeAsync(390, 844);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=window.innerWidth"));
        await page.ScreenshotAsync(new() { Path = Path.Combine(screenshots, "managed-mobile.png"), FullPage = true });
        using var viewerBrowser = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await HttpSecurityTests.Login(viewerBrowser, (await users.FindByIdAsync(viewer.UserId))!.UserName!);
        var viewerHtml = await viewerBrowser.GetStringAsync(path);
        Assert.DoesNotContain("Request wallet", viewerHtml);
        Assert.DoesNotContain(wallet.Address, viewerHtml);

    }
}
