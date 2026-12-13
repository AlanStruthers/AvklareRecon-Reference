using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Web.Demonstration;
using Avklare.Recon.Web.Identity;
using Avklare.Recon.Web.Portfolio;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class GuidedDemoTests
{
    private static readonly PortfolioActor Owner = new("owner", "active");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SavedCaptureReplaysExactlyAndRetryUsesTheSameReceipt()
    {
        var fixture = new OfflineStore();
        var (a, b) = await fixture.FundedPair();
        var demo = new GuidedDemo(fixture);
        var id = Guid.NewGuid();
        await demo.RunAsync(Owner, id, a, b, fixture.Epoch, default);
        await demo.RunAsync(Owner, id, a, b, fixture.Epoch, default);
        Assert.Equal(1, fixture.Seals);
        Assert.Empty(await demo.ReadAsync(new("other", "active"), id, default));
        var row = Assert.Single(await demo.ReadAsync(Owner, id, default));
        var result = GuidedDemo.Replay(row);
        Assert.Equal(["P01", "P02", "P03", "P04"], result.Payments.Select(payment => payment.Step));
        Assert.Equal("9049970", result.Wallets[0].Result.Balance.ObservedClosing!.Quantity.ToString());
        Assert.Equal("11949990", result.Wallets[1].Result.Balance.ObservedClosing!.Quantity.ToString());
        Assert.All(result.Wallets, wallet =>
        {
            Assert.Equal(BalanceStatus.Agree, wallet.Result.Balance.Status);
            Assert.Equal(CoverageStatus.Unknown, wallet.Result.Coverage.Status);
            Assert.Equal(StatementEligibilityStatus.InvalidEvidence, wallet.VerifiedEligibility);
            Assert.Equal(StatementEligibilityStatus.InvalidEvidence, wallet.DemonstrationEligibility);
        });
        Assert.Throws<InvalidDataException>(() => GuidedDemo.Replay(row with { Capture = row.Capture + " " }));
        var altered = row.Capture.Replace("9049970", "9049971", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => GuidedDemo.Replay(row with { Capture = altered, CaptureHash = Hash(altered) }));
    }

    [Fact]
    public async Task RequestedEpochAndFundingDigestMustStillMatchAtSeal()
    {
        var fixture = new OfflineStore();
        var (a, b) = await fixture.FundedPair();
        var demo = new GuidedDemo(fixture);
        await Assert.ThrowsAsync<InvalidDataException>(() => demo.RunAsync(Owner, Guid.NewGuid(), a, b, Guid.NewGuid(), default));
        fixture.BeforeSeal = () => fixture.FundingChanged = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => demo.RunAsync(Owner, Guid.NewGuid(), a, b, fixture.Epoch, default));
        Assert.Equal(0, fixture.Seals);
    }

    [Fact]
    public async Task ManagedPageGuidesCreateFundAndSealThroughOfflinePorts()
    {
        var fixture = new OfflineStore();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(AccessPolicies.Register);
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRazorComponents();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddIdentityCore<ApplicationUser>().AddUserStore<UnusedUserStore>();
        builder.Services.AddScoped<PortfolioSession>();
        builder.Services.AddSingleton<IManagedWalletOperations>(fixture);
        builder.Services.AddSingleton<IWalletPortfolio>(fixture);
        builder.Services.AddSingleton<IGuidedDemoStore>(fixture);
        builder.Services.AddSingleton(new ManagedWalletSettings(true, fixture.Epoch, "fixture", GuidedDemo: true));
        builder.Services.AddScoped<GuidedDemo>();
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            var user = http.Request.Headers.ContainsKey("X-Other") ? "other" : Owner.UserId;
            var role = http.Request.Headers.ContainsKey("X-Viewer") ? AccessPolicies.Viewer : AccessPolicies.Accountant;
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.NameIdentifier, user), new("AspNet.Identity.SecurityStamp", Owner.SessionStamp),
                    new("avklare:active", "true"), new(ClaimTypes.Role, role)], "Offline test"));
            await next(http);
        });
        app.UseRouting();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.Use(async (http, next) =>
        {
            if (http.Request.Method == "POST")
            {
                try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
                catch (AntiforgeryValidationException) { http.Response.StatusCode = 400; return; }
            }
            await next(http);
        });
        app.MapManagedWallets();
        app.MapGuidedDemo();
        app.MapRazorComponents<Home>();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var cookies = new CookieContainer();
        const string managed = "/wallets/managed";
        const string runPath = "/wallets/managed/demo/run";
        async Task<string> Page(string path)
        {
            using var response = await client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values) cookies.SetCookies(client.BaseAddress!, value);
            return await response.Content.ReadAsStringAsync();
        }
        async Task<HttpResponseMessage> Post(string path, string html, Dictionary<string, string> fields)
        {
            fields["__RequestVerificationToken"] = Field(html, "__RequestVerificationToken");
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(client.BaseAddress!));
            return await client.SendAsync(request);
        }

        for (var i = 1; i <= 2; i++)
        {
            var page = await Page(managed);
            Assert.Contains("Create two wallets", page);
            Assert.DoesNotContain("Run and save reconciliation", page);
            var wallet = Field(page, "WalletId");
            using var create = await Post(managed + "/change", page, new()
            {
                ["Action"] = "Create", ["OperationId"] = Field(page, "OperationId"), ["WalletId"] = wallet, ["Label"] = "Wallet " + i
            });
            Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
            page = await Page(managed);
            Assert.Contains("Request offline funding", page);
            using var fund = await Post(managed + "/change", page, new()
            {
                ["Action"] = "Fund", ["OperationId"] = Guid.NewGuid().ToString("D"), ["WalletId"] = wallet, ["Version"] = "1"
            });
            Assert.Equal(HttpStatusCode.Redirect, fund.StatusCode);
        }
        client.DefaultRequestHeaders.Add("X-Viewer", "1");
        Assert.DoesNotContain("Run and save reconciliation", await Page(managed));
        client.DefaultRequestHeaders.Remove("X-Viewer");
        var funded = await Page(managed);
        Assert.Contains("Run and save reconciliation", funded);
        Assert.Contains("name=\"FundingA\"", funded);
        Assert.Contains("name=\"FundingB\"", funded);
        var receipts = fixture.FundedOperations;
        var request = new Dictionary<string, string> { ["RunId"] = Field(funded, "RunId"),
            ["FundingA"] = receipts[0].ToString("D"), ["FundingB"] = receipts[1].ToString("D") };
        using var noToken = await client.PostAsync(runPath, new FormUrlEncodedContent(request));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using var duplicate = await Post(runPath, funded, new(request) { ["FundingB"] = request["FundingA"] });
        Assert.Equal(HttpStatusCode.Redirect, duplicate.StatusCode);
        Assert.Equal("/wallets/managed?demoProblem=selection", duplicate.Headers.Location!.OriginalString);
        Assert.Equal(0, fixture.Seals);
        using var run = await Post(runPath, funded, request);
        Assert.Equal(HttpStatusCode.Redirect, run.StatusCode);
        Assert.Equal($"{managed}?demoRun={request["RunId"]}#demo-result", run.Headers.Location!.OriginalString);
        Assert.Equal(1, fixture.Seals);
        var saved = await Page(run.Headers.Location!.OriginalString.Split('#')[0]);
        Assert.True(saved.Contains("Saved reconciliation", StringComparison.Ordinal),
            Regex.Match(saved, "<p role=\"alert\">[^<]+</p>").Value);
        Assert.Contains("P04", saved);
        Assert.Contains("9049970", saved);
        Assert.Contains("statements are blocked", saved);
        Assert.DoesNotContain("Run and save reconciliation", saved);
        client.DefaultRequestHeaders.Add("X-Other", "1");
        var unrelated = await Page(run.Headers.Location!.OriginalString.Split('#')[0]);
        Assert.Contains("saved demonstration is unavailable", unrelated);
        Assert.DoesNotContain("9049970", unrelated);
    }

    private static string Field(string html, string name)
    {
        var field = Regex.Match(html, "name=\"" + Regex.Escape(name) + "\" value=\"([^\"]+)\"");
        Assert.True(field.Success, "Missing form field " + name);
        return WebUtility.HtmlDecode(field.Groups[1].Value);
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.Unicode.GetBytes(text));

    private sealed class OfflineStore : IGuidedDemoStore, IManagedWalletOperations, IWalletPortfolio
    {
        private readonly List<PortfolioWallet> wallets = [];
        private readonly List<ManagedOperation> operations = [];
        private readonly Dictionary<Guid, DemoCaptureRow> rows = [];
        public Guid Epoch { get; } = Guid.NewGuid();
        public int Seals { get; private set; }
        public bool FundingChanged { get; set; }
        public Action? BeforeSeal { get; set; }
        public Guid[] FundedOperations => operations.Where(op => op.Observation == "Attributable").Select(op => op.OperationId).ToArray();

        public async Task<(Guid A, Guid B)> FundedPair()
        {
            for (var i = 0; i < 2; i++)
            {
                var wallet = Guid.NewGuid();
                await ReserveAsync(Owner, "Create", Guid.NewGuid(), wallet, null, $"Wallet {i}", null, default);
                await ReserveAsync(Owner, "Fund", Guid.NewGuid(), wallet, 1, null, Epoch, default);
            }
            return (FundedOperations[0], FundedOperations[1]);
        }

        public Task ReserveAsync(PortfolioActor actor, string action, Guid operation, Guid wallet, long? version,
            string? label, Guid? epoch, CancellationToken token, bool live = false)
        {
            Assert.Equal(Owner, actor);
            Assert.False(live);
            if (action == "Create")
            {
                var address = wallets.Count == 0 ? "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh" : "rG1QQv2nh2gr7RCZ1P8YYcBUKCCN633jCn";
                wallets.Add(new(wallet, address, label!, "Pending", 1, new DateTime(2026, 1, 1), "[]", "Unestablished"));
                operations.Add(new(operation, wallet, "Done", address, 1, null, null, null, null, false, false));
            }
            else
            {
                Assert.Equal(Epoch, epoch);
                Assert.Equal(1L, version);
                var selected = wallets.Single(row => row.WalletId == wallet);
                var opening = wallet == wallets[0].WalletId ? "10000000" : "11000000";
                operations.Add(new(operation, wallet, "Done", selected.Address, 1, "Acknowledged", "Attributable",
                    opening, "12", false, false));
            }
            return Task.CompletedTask;
        }

        Task<IReadOnlyList<PortfolioWallet>> IWalletPortfolio.ReadAsync(PortfolioActor actor, Guid? walletId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PortfolioWallet>>(actor == Owner ? wallets : []);

        Task<IReadOnlyList<ManagedOperation>> IManagedWalletOperations.ReadAsync(PortfolioActor actor, Guid? wallet, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ManagedOperation>>(actor == Owner ? operations : []);

        public Task<IReadOnlyList<DemoCaptureRow>> ReadDemoAsync(PortfolioActor actor, Guid? run, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<DemoCaptureRow>>(actor == Owner ? rows.Values.Where(row => run is null || row.RunId == run).ToArray() : []);

        public Task<DemoFundingSnapshot> PrepareDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB,
            Guid epoch, CancellationToken token)
        {
            Assert.Equal(Owner, actor);
            if (rows.TryGetValue(run, out var row))
                return Task.FromResult(new DemoFundingSnapshot(row.FundingInputs, row.FundingHash, true));
            var funding = JsonSerializer.Serialize(new[] { Funding(fundingA, "A", 'A'), Funding(fundingB, "B", 'B') }, Json);
            return Task.FromResult(new DemoFundingSnapshot(funding, Hash(funding), false));
        }

        private GuidedFunding Funding(Guid receipt, string role, char digit)
        {
            var funded = operations.Single(op => op.OperationId == receipt && op.Observation == "Attributable");
            return new(role, receipt, funded.WalletId, 1, funded.Address!, "fixture", Epoch, 1, new(digit, 64), new('C', 64),
                23, funded.DeliveredDrops!, new(FundingChanged ? 'F' : 'D', 64));
        }

        public async Task SealDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB, Guid epoch,
            byte[] fundingHash, string capture, CancellationToken token)
        {
            BeforeSeal?.Invoke();
            var input = await PrepareDemoAsync(actor, run, fundingA, fundingB, epoch, token);
            if (!input.FundingHash.AsSpan().SequenceEqual(fundingHash))
                throw new InvalidDataException("Funding changed.");
            rows.Add(run, new(run, fundingA, fundingB, input.FundingInputs, fundingHash, capture, Hash(capture), DateTime.UnixEpoch));
            Seals++;
        }

        Task<IReadOnlyList<OpeningRevision>> IWalletPortfolio.RevisionsAsync(PortfolioActor actor, Guid walletId, CancellationToken token) => throw new NotSupportedException();
        Task<IReadOnlyList<PortfolioSample>> IWalletPortfolio.SamplesAsync(PortfolioActor actor, CancellationToken token) => throw new NotSupportedException();
        Task<PortfolioWallet> IWalletPortfolio.ExecuteAsync(PortfolioActor actor, WalletCommand command, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class UnusedUserStore : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
