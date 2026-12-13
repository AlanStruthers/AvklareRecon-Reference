using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Web.Demonstration;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class NativeXrpSampleTests
{
    [Theory]
    [InlineData(1, 100, 102, "8749980", "11250000", 2)]
    [InlineData(2, 102, 104, "9049970", "10949990", 2)]
    [InlineData(0, 100, 104, "9049970", "10949990", 4)]
    public void BaselineUsesExactFixtureObservationsWithNoStatementEligibility(int period, int opening, int closing,
        string closingA, string closingB, int payments)
    {
        var wallets = NativeXrpSample.Reconcile(period, SampleCondition.Baseline);
        Assert.Equal(["A", "B"], wallets.Select(wallet => wallet.Role));
        for (var i = 0; i < wallets.Count; i++)
        {
            var wallet = wallets[i];
            var result = wallet.Result;
            Assert.Equal("offline-walkthrough", result.Capture.Scope.AccountAsset.Account.Network.Source);
            Assert.Equal("XRP", result.Capture.Scope.AccountAsset.Asset.Currency);
            Assert.Equal(opening, result.Balance.Opening!.Sequence);
            Assert.Equal(closing, result.Balance.ObservedClosing!.Sequence);
            Assert.Equal(i == 0 ? closingA : closingB, result.Balance.ObservedClosing.Quantity.ToString());
            Assert.Equal(result.Balance.CalculatedClosing, result.Balance.ObservedClosing.Quantity);
            Assert.Equal(BalanceStatus.Agree, result.Balance.Status);
            Assert.Equal(CoverageStatus.Unknown, result.Coverage.Status);
            Assert.True(result.Coverage.Reasons.HasFlag(CoverageReason.DurableCaptureUnverified));
            Assert.Equal(StatementEligibilityStatus.InvalidEvidence, wallet.VerifiedEligibility);
            Assert.Equal(StatementEligibilityStatus.InvalidEvidence, wallet.DemonstrationEligibility);
            Assert.Equal(payments, result.Capture.Records.Length);
        }
        var fees = wallets.SelectMany(wallet => wallet.Result.Capture.Movements)
            .Where(move => move.Id.Component == "Network fee").ToArray();
        Assert.Equal(payments, fees.Length);
        Assert.All(fees, fee => Assert.Equal("-10", fee.Quantity.ToString()));
    }

    [Fact]
    public void MissingRecordLeavesKnownGapAndDoesNotAlterTheObservedBalances()
    {
        var wallets = NativeXrpSample.Reconcile(1, SampleCondition.MissingRecord);
        Assert.Collection(wallets, a =>
        {
            Assert.Equal("-1000010", Amount(a.Result.Balance.Difference));
            Assert.Equal("8749980", Amount(a.Result.Balance.ObservedClosing?.Quantity));
            Assert.Equal("-1000010", Amount(NativeXrpSample.Reconcile(1, SampleCondition.Baseline)[0].Result.Capture
                .Movements.Where(move => move.Id.Evidence.Value == "P01")
                .Aggregate(default(ExactQuantity), (sum, move) => sum + move.Quantity)));
        }, b =>
        {
            Assert.Equal("1000000", Amount(b.Result.Balance.Difference));
            Assert.Equal("11250000", Amount(b.Result.Balance.ObservedClosing?.Quantity));
        });
        foreach (var wallet in wallets)
        {
            Assert.Equal(CoverageStatus.Incomplete, wallet.Result.Coverage.Status);
            Assert.Equal(BalanceStatus.Disagree, wallet.Result.Balance.Status);
            Assert.Equal(101, Assert.Single(wallet.Result.Capture.Coverage!.KnownGaps).First);
            Assert.Equal("P02", Assert.Single(wallet.Result.Capture.Records).Id.Value);
        }
    }

    [Theory]
    [InlineData((int)SampleCondition.Discrepancy, BalanceStatus.Disagree, "1")]
    [InlineData((int)SampleCondition.MissingClosing, BalanceStatus.Unknown, null)]
    public void BalanceEvidenceChangesWithoutChangingHistory(int condition, BalanceStatus status, string? difference)
    {
        var baseline = NativeXrpSample.Reconcile(2, SampleCondition.Baseline);
        var wallets = NativeXrpSample.Reconcile(2, (SampleCondition)condition);
        Assert.Equal(status, wallets[0].Result.Balance.Status);
        Assert.Equal(difference, Amount(wallets[0].Result.Balance.Difference));
        Assert.Equal(BalanceStatus.Agree, wallets[1].Result.Balance.Status);
        for (var i = 0; i < wallets.Count; i++)
        {
            Assert.Equal(baseline[i].Result.Coverage, wallets[i].Result.Coverage);
            Assert.Equal(baseline[i].Result.Capture.Records.ToArray(), wallets[i].Result.Capture.Records.ToArray());
        }
    }

    [Fact]
    public async Task SamplePageRendersReadOnlyFormAndRefusesInvalidSelection()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(AccessPolicies.Register);
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRazorComponents();
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new("avklare:active", "true"), new(ClaimTypes.Role, AccessPolicies.Viewer)], "Offline test"));
            await next(http);
        });
        app.UseRouting();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapReconciliationSampleDownload();
        app.MapRazorComponents<Home>();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var initial = await client.GetStringAsync("/reconciliation");
        Assert.Contains("Run sample", initial);
        Assert.DoesNotContain("Captured transactions", initial);
        var discrepancy = await client.GetStringAsync("/reconciliation?period=2&condition=discrepancy");
        Assert.Contains("method=\"get\"", discrepancy);
        Assert.Contains("P03", discrepancy);
        Assert.Contains("P04", discrepancy);
        Assert.DoesNotContain("P01", discrepancy);
        Assert.Contains("9049971", discrepancy);
        Assert.Contains("Discrepancy", discrepancy);
        Assert.Contains("capture not sealed", discrepancy);
        var invalid = await client.GetStringAsync("/reconciliation?period=3&condition=discrepancy");
        Assert.Contains("Select a supported sample period", invalid);
        Assert.DoesNotContain("Captured transactions", invalid);

        var statements = await client.GetStringAsync(Link(initial, "Statements"));
        var evidence = await client.GetStringAsync(Link(initial, "Evidence"));
        Assert.Contains("<h2>How we checked</h2>", evidence);
        Assert.Contains("fictional", evidence);
        var rows = Regex.Matches(statements, @"<tr>(.*?)</tr>", RegexOptions.Singleline)
            .Where(row => row.Value.Contains("scope=\"row\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, rows.Length);

        foreach (var (role, row) in NativeXrpSample.WalletRoles.Zip(rows))
        {
            var path = $"/reconciliation?wallet={role}&period=all";
            var detailsPath = Link(evidence, $"See Wallet {role} reconciliation details");
            Assert.Equal(path + "&condition=baseline#sample-details", detailsPath);
            var baseline = await client.GetStringAsync(detailsPath);
            Assert.Contains($"<h2>Wallet {role}</h2>", baseline);
            Assert.Contains($"name=\"wallet\" value=\"{role}\"", baseline);
            Assert.Contains("<details id=\"sample-details\" open>", baseline);
            Assert.Contains("Network fee", baseline);
            Assert.Contains("Observed close", baseline);
            Assert.Contains("History coverage", baseline);
            Assert.Contains($"<th scope=\"row\">Wallet {role}</th>", row.Value);
            Assert.Contains("Both periods, 2026-01-01 to 2026-01-03 (exclusive, UTC)", row.Value);
            var statementsDownload = Link(row.Value, "Download sample CAMT.053");
            var baselineDownload = Link(baseline, "Download sample CAMT.053");
            Assert.Equal(baselineDownload, statementsDownload);
            var bytes = await client.GetByteArrayAsync(statementsDownload);
            Assert.NotEmpty(bytes);
            Assert.Equal(await client.GetByteArrayAsync(baselineDownload), bytes);
            var missing = await client.GetStringAsync(path + "&condition=missing-record");
            Assert.Contains($"<h2>Wallet {role}</h2>", missing);
            Assert.Contains("Missing fixture sequence 101", missing);
            Assert.DoesNotContain("Download sample CAMT.053", missing);
        }
    }

    internal static string Link(string html, string text)
    {
        var match = Regex.Match(html, $"<a[^>]*\\bhref=\"([^\"]+)\"[^>]*>{Regex.Escape(text)}</a>");
        Assert.True(match.Success, $"Missing link: {text}");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static string? Amount(ExactQuantity? value) => value?.ToString();
}
