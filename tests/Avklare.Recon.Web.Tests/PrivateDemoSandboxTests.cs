using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avklare.Recon.Core;
using Avklare.Recon.Formats;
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

public sealed class PrivateDemoSandboxTests
{
    private const string Sandbox = "/demo-sandbox";
    private const string Run = Sandbox + "/runs";

    [Theory]
    [InlineData("A", "B", "9049970", "-950030", "-1000010", 3)]
    [InlineData("B", "A", "10949990", "949990", "1000000", 1)]
    public async Task WalletBaselineDownloadMatchesReconciliationAndMissingScenarioStaysAvailable(
        string role, string otherRole, string close, string net, string missingDifference, int fees)
    {
        await using var app = await StartHost("Development", IPAddress.Loopback);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        var browser = new Browser(client);
        var walletPath = $"{Sandbox}/wallets/{role}";
        var downloadPath = walletPath + "/camt053";
        using var unavailable = await browser.Send(downloadPath);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        using var started = await browser.Post(Sandbox + "/start", await browser.Page());
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        var landing = await browser.Page();
        Assert.Contains($"href=\"{walletPath}\">Wallet {role}</a>", landing);

        var evidence = await browser.Page(NativeXrpSampleTests.Link(landing, "Evidence"));
        var detailsPath = NativeXrpSampleTests.Link(evidence, $"See Wallet {role} reconciliation details");
        Assert.Equal(walletPath + "#sample-details", detailsPath);
        var baseline = await browser.Page(detailsPath);
        Assert.Contains($"<h2>Wallet {role}</h2>", baseline);
        Assert.DoesNotContain($"Wallet {otherRole}", baseline);
        Assert.Contains($"<th scope=\"row\">{role}</th><td>10000000</td><td>{net}</td>", baseline);
        Assert.Contains($"<td>{close}</td><td>{close}</td>", baseline);
        Assert.Contains("<td>0</td><td>Agrees</td>", baseline);
        Assert.Contains("2026-01-01 to 2026-01-03 (exclusive, UTC)", baseline);
        Assert.Contains($"href=\"{downloadPath}\">Download sample CAMT.053</a>", baseline);

        var statements = await browser.Page(NativeXrpSampleTests.Link(landing, "Statements"));
        Assert.Matches($@"<th scope=""row"">Wallet {role}</th>\s*<td>Both periods, 2026-01-01 to 2026-01-03 \(exclusive, UTC\)</td>\s*<td><a href=""{downloadPath}""", statements);
        using var download = await browser.Send(NativeXrpSampleTests.Link(baseline, "Download sample CAMT.053"));
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.True(download.Headers.CacheControl?.NoStore);
        Assert.Equal("application/xml", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"avklare-sample-wallet-{role.ToLowerInvariant()}-camt053.xml",
            download.Content.Headers.ContentDisposition?.FileNameStar);
        var bytes = await download.Content.ReadAsByteArrayAsync();
        var statementLink = Regex.Match(statements, $@"<a href=""([^""]+)""\s+aria-label=""Download sample CAMT.053 for Wallet {role}""");
        Assert.True(statementLink.Success);
        using var statement = await browser.Send(statementLink.Groups[1].Value);
        Assert.Equal(HttpStatusCode.OK, statement.StatusCode);
        Assert.Equal(bytes, await statement.Content.ReadAsByteArrayAsync());
        using var repeated = await browser.Send(downloadPath);
        Assert.Equal(bytes, await repeated.Content.ReadAsByteArrayAsync());
        using var stream = new MemoryStream(bytes);
        var xml = XDocument.Load(stream);
        XNamespace ns = Camt053Renderer.Namespace;
        Assert.Equal($"Wallet {role}", xml.Descendants(ns + "Nm").Single().Value);
        Assert.Equal($"WALLET-{role}", xml.Descendants(ns + "Othr").Single().Element(ns + "Id")!.Value);
        Assert.Equal("XRP", xml.Descendants(ns + "Ccy").Single().Value);
        Assert.Contains($"sample | Wallet {role} | Both periods | Fixture sequences 101-104",
            xml.Descendants(ns + "AddtlStmtInf").Single().Value);
        Assert.Equal("2026-01-01T00:00:00Z", xml.Descendants(ns + "FrDtTm").Single().Value);
        Assert.Equal("2026-01-03T00:00:00Z", xml.Descendants(ns + "ToDtTm").Single().Value);
        var balances = xml.Descendants(ns + "Bal").ToArray();
        Assert.Equal(["OPBD", "CLBD"], balances.Select(b => b.Descendants(ns + "Cd").Single().Value));
        Assert.Equal(["10000000", close], balances.Select(Drops));

        var entries = xml.Descendants(ns + "Ntry").ToArray();
        Assert.Equal(4 + fees, entries.Length);
        Assert.Equal(fees, entries.Count(entry => entry.Descendants(ns + "Cd").Single().Value == "Network fee"));
        foreach (var entry in entries)
        {
            var trace = entry.Element(ns + "AddtlNtryInf")!.Value;
            var match = Regex.Match(trace, @"^Sequence (\d+), evidence (P\d+)$");
            Assert.True(match.Success);
            var component = entry.Descendants(ns + "Cd").Single().Value;
            Assert.Contains($"<td>{match.Groups[1]}</td><th scope=\"row\">{match.Groups[2]}</th><td>{role}</td>", baseline);
            Assert.Matches($@"{match.Groups[2]}</th><td>{role}</td>\s*<td>{component}</td><td>{Drops(entry)}</td>", baseline);
        }
        Assert.Equal(net, entries.Aggregate(default(ExactQuantity), (sum, entry) => sum + ExactQuantity.Parse(Drops(entry))).ToString());

        var missing = await browser.Page(walletPath + "?condition=missing-record");
        Assert.Contains($"<h2>Wallet {role}</h2>", missing);
        Assert.Contains("Missing fixture sequence 101", missing);
        Assert.Contains($"<td>{missingDifference}</td><td>Discrepancy</td>", missing);
        Assert.DoesNotContain("P01", missing);
        Assert.DoesNotContain("Download sample CAMT.053", missing);

        string Drops(XElement item)
        {
            var amount = item.Element(ns + "Amt")!;
            Assert.Equal("XRP", amount.Attribute("Ccy")!.Value);
            var magnitude = ExactQuantity.Parse(amount.Value).ToScaledInteger(6);
            return (item.Element(ns + "CdtDbtInd")!.Value == "DBIT" ? -magnitude : magnitude).ToString();
        }
    }

    [Fact]
    public async Task ReaderReopensTheOperatorsRunAndAnotherSandboxCannotReadIt()
    {
        await using var app = await StartHost("Development", IPAddress.Loopback);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        var first = new Browser(client);

        var landing = await first.Page();
        Assert.Contains("Start a private sandbox", landing);
        using var noToken = await first.Send(Sandbox + "/start", HttpMethod.Post);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using var started = await first.Post(Sandbox + "/start", landing);
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        var setCookie = Assert.Single(started.Headers.GetValues("Set-Cookie"));
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);

        var operatorPage = await first.Page();
        Assert.Contains("Operator mode", operatorPage);
        Assert.Contains("Wallet A", operatorPage);
        Assert.Contains("Wallet B", operatorPage);
        using var created = await first.Post(Run, operatorPage);
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var runPath = created.Headers.Location!.OriginalString;
        Assert.StartsWith(Run + "/", runPath);
        Assert.True(Guid.TryParse(runPath[(Run.Length + 1)..], out var runId));
        using var retry = await first.Post(Run, operatorPage);
        Assert.Equal(created.Headers.Location, retry.Headers.Location);
        var original = await first.Page(runPath);
        Assert.Contains(runId.ToString(), original);
        Assert.Contains("9049970", original);
        Assert.Contains("P04", original);
        Assert.Contains("History completeness is unknown", original);
        Assert.Contains("Statement preview", original);
        Assert.Contains("capture not sealed", original);

        using var switched = await first.Post(Sandbox + "/mode/reader", original);
        Assert.Equal(HttpStatusCode.Redirect, switched.StatusCode);
        var readerPage = await first.Page();
        Assert.DoesNotContain("Run sample reconciliation", readerPage);
        Assert.Contains(runPath, readerPage);
        using var refused = await first.Post(Run, operatorPage);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var reopened = await first.Page(runPath);
        Assert.Contains("Reader mode", reopened);
        var resultHeading = "<h2>Saved reconciliation</h2>";
        Assert.Equal(original[original.IndexOf(resultHeading, StringComparison.Ordinal)..],
            reopened[reopened.IndexOf(resultHeading, StringComparison.Ordinal)..]);

        var second = new Browser(client);
        using var anonymous = await second.Send(runPath);
        Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);
        using var secondStarted = await second.Post(Sandbox + "/start", await second.Page());
        Assert.Equal(HttpStatusCode.Redirect, secondStarted.StatusCode);
        using var secondRun = await second.Post(Run, await second.Page());
        Assert.Equal(HttpStatusCode.Redirect, secondRun.StatusCode);
        Assert.NotEqual(created.Headers.Location, secondRun.Headers.Location);
        using var foreign = await second.Send(runPath);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var unavailable = await foreign.Content.ReadAsStringAsync();
        Assert.Contains("Run unavailable", unavailable);
        Assert.DoesNotContain(runId.ToString(), unavailable);
        Assert.DoesNotContain("9049970", unavailable);
    }

    [Theory]
    [InlineData("Production", "127.0.0.1", "https", true)]
    [InlineData("Development", "192.0.2.1", "https", true)]
    [InlineData("Development", "127.0.0.1", "http", true)]
    [InlineData("Development", "127.0.0.1", "https", false)]
    public async Task SandboxRequiresLocalDevelopmentOverHttps(string environment, string address, string scheme, bool loopbackHost)
    {
        await using var app = await StartHost(environment, IPAddress.Parse(address), loopbackHost);
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri($"{scheme}://localhost");
        using var page = await client.GetAsync(Sandbox);
        using var post = await client.PostAsync(Sandbox + "/start", null);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    private static async Task<WebApplication> StartHost(string environment, IPAddress address, bool loopbackHost = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(AccessPolicies.Register);
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRazorComponents();
        builder.Services.AddSingleton<PrivateDemoSandbox>();
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Connection.RemoteIpAddress = address;
            await next(http);
        });
        app.MapPrivateDemoSandbox(loopbackHost);
        app.UseRouting();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapRazorComponents<Home>();
        await app.StartAsync();
        return app;
    }

    private sealed class Browser(HttpClient client)
    {
        private readonly CookieContainer cookies = new();

        public async Task<string> Page(string path = Sandbox)
        {
            using var response = await Send(path);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadAsStringAsync();
        }

        public Task<HttpResponseMessage> Post(string path, string page)
        {
            var token = Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
            Assert.True(token.Success);
            return Send(path, HttpMethod.Post, new FormUrlEncodedContent(
                [new("__RequestVerificationToken", WebUtility.HtmlDecode(token.Groups[1].Value))]));
        }

        public async Task<HttpResponseMessage> Send(string path, HttpMethod? method = null, HttpContent? content = null)
        {
            var uri = new Uri(client.BaseAddress!, path);
            using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri) { Content = content };
            request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(uri));
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var headers))
                foreach (var header in headers)
                    cookies.SetCookies(uri, header);
            return response;
        }
    }
}
