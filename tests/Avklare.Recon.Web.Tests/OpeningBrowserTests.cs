using System.Net;
using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Testing;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    private async Task<HttpClient> OpeningBrowser(PortfolioActor actor)
    {
        using var scope=fixture.Factory.Services.CreateScope();
        var user=await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(actor.UserId);
        var client=fixture.Factory.Browser(); await HttpSecurityTests.Login(client,user!.UserName!);return client;
    }
    [Fact]
    public async Task OpeningBrowserDesktopMobileRequestReviewExplicitAcceptanceAndScreenshots()
    {
        var actor=await Actor(); var wallet=await Store().ExecuteAsync(actor,Register());
        using var client=await OpeningBrowser(actor);
        using var playwright=await Playwright.CreateAsync();
        await using var browser=await playwright.Chromium.LaunchAsync(new(){Headless=true,ExecutablePath=@"C:\Program Files\Google\Chrome\Application\chrome.exe"});
        var page=await browser.NewPageAsync(new(){ViewportSize=new(){Width=1440,Height=1000}});string? redirect=null;
        await page.RouteAsync("**/*",async route=>
        {
            if(new Uri(route.Request.Url).Host!="localhost"){await route.AbortAsync();return;}
            using var request=new HttpRequestMessage(new HttpMethod(route.Request.Method),route.Request.Url);
            if(route.Request.PostDataBuffer is {} body){request.Content=new ByteArrayContent(body);if(route.Request.Headers.TryGetValue("content-type",out var ct))request.Content.Headers.TryAddWithoutValidation("Content-Type",ct);}
            using var response=await client.SendAsync(request);
            if(route.Request.Method=="POST" && response.StatusCode==HttpStatusCode.Redirect){redirect=response.Headers.Location!.OriginalString;await route.FulfillAsync(new(){Status=200,ContentType="text/html",Body="<html><body>Local redirect verified.</body></html>"});return;}
            var headers=response.Headers.Concat(response.Content.Headers).Where(h=>!new[]{"Set-Cookie","Content-Length","Transfer-Encoding"}.Contains(h.Key,StringComparer.OrdinalIgnoreCase)).ToDictionary(h=>h.Key,h=>string.Join(",",h.Value),StringComparer.OrdinalIgnoreCase);
            await route.FulfillAsync(new(){Status=(int)response.StatusCode,Headers=headers,BodyBytes=await response.Content.ReadAsByteArrayAsync()});
        });
        async Task Submit(string name){redirect=null;await page.GetByRole(AriaRole.Button,new(){Name=name,Exact=true}).ClickAsync();Assert.NotNull(redirect);await page.GotoAsync("https://localhost"+redirect);}
        var url="https://localhost/wallets/"+wallet.WalletId+"/observations";
        var output=Path.Combine(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")!,"screenshots");Directory.CreateDirectory(output);
        await page.GotoAsync(url);await page.GetByRole(AriaRole.Heading,new(){Name="Historical opening observations",Exact=true}).WaitForAsync();
        Assert.Empty(await Openings().ReadAsync(actor,wallet.WalletId));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"opening-empty-desktop.png"),FullPage=true});
        await WaitOpeningRate();
        await Submit("Request historical opening observation");Assert.Single(await Openings().ReadAsync(actor,wallet.WalletId));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"opening-queued-desktop.png"),FullPage=true});
        var f=new OpeningFixture();await new OpeningWorker(Work(),new XrplOpeningReader(f.Endpoint),f).RunOnceAsync(Guid.NewGuid());
        await page.GotoAsync(url);await page.GetByRole(AriaRole.Button,new(){Name="Accept observed opening balances",Exact=true}).WaitForAsync();
        Assert.Empty(await Openings().SelectionsAsync(actor,wallet.WalletId));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"opening-review-desktop.png"),FullPage=true});
        await page.SetViewportSizeAsync(390,844);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=window.innerWidth"));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"opening-review-mobile.png"),FullPage=true});
        await page.GetByRole(AriaRole.Checkbox).CheckAsync();await Submit("Accept observed opening balances");
        Assert.Single(await Openings().SelectionsAsync(actor,wallet.WalletId));Assert.Equal(wallet,Assert.Single(await Store().ReadAsync(actor)));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"opening-accepted-mobile.png"),FullPage=true});
        Assert.Equal(0,await page.EvaluateAsync<int>("document.querySelectorAll('script').length"));
    }
    [Fact]
    public async Task OpeningHttpAntiforgeryForgedOwnerForeignWalletViewerAndExplicitConfirmation()
    {
        var (actor,wallet,job)=await Opening();using var client=await OpeningBrowser(actor);
        var url="/wallets/"+wallet.WalletId+"/observations";
        var form=new Dictionary<string,string>{{"Action","Accept"},{"OperationId",Guid.NewGuid().ToString()},{"WalletId",wallet.WalletId.ToString()},{"JobId",job.JobId.ToString()}};
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsync("/portfolio/opening",new FormUrlEncodedContent(form))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await HttpSecurityTests.Post(client,url,"/portfolio/opening",form)).StatusCode);
        form["Confirm"]="accept-observed-balances";form["OwnerId"]="forged";
        Assert.Equal(HttpStatusCode.BadRequest,(await HttpSecurityTests.Post(client,url,"/portfolio/opening",form)).StatusCode);form.Remove("OwnerId");
        var other=await Actor("Administrator");using var otherClient=await OpeningBrowser(other);
        Assert.Contains("Wallet unavailable",await otherClient.GetStringAsync(url));
        Assert.Equal(HttpStatusCode.BadRequest,(await HttpSecurityTests.Post(otherClient,"/settings","/portfolio/opening",form)).StatusCode);
        var viewer=await Actor("Viewer");using var viewerClient=await OpeningBrowser(viewer);
        Assert.Equal(HttpStatusCode.Redirect,(await HttpSecurityTests.Post(viewerClient,"/settings","/portfolio/opening",form)).StatusCode);
        var worker=Guid.NewGuid();await Finish(worker,(await Work().ClaimAsync(worker))!);
    }
}
