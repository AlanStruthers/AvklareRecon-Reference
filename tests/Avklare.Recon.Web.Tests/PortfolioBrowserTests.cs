using System.Net;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class PortfolioBrowserTests(WebFixture fixture)
{
    private async Task<string> Create(string role)
    {
        using var scope=fixture.Factory.Services.CreateScope();var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user=new ApplicationUser{UserName="mission016-browser-"+Guid.NewGuid().ToString("N"),DisplayName="Portfolio browser",IsActive=true};
        Assert.True((await users.CreateAsync(user,WebFixture.Password)).Succeeded);Assert.True((await users.AddToRoleAsync(user,role)).Succeeded);return user.UserName;
    }
    [Fact]
    public async Task DesktopMobileOnboardingRevisionRetirementAndUnknownZeroScreenshots()
    {
        using var client=fixture.Factory.Browser();await HttpSecurityTests.Login(client,await Create("Accountant"));
        using var playwright=await Playwright.CreateAsync();await using var browser=await playwright.Chromium.LaunchAsync(new(){Headless=true,ExecutablePath=@"C:\Program Files\Google\Chrome\Application\chrome.exe"});
        var page=await browser.NewPageAsync(new(){ViewportSize=new(){Width=1440,Height=1000}});
        string? redirect=null;
        async Task Submit(string button)
        {
            redirect=null;
            await page.GetByRole(AriaRole.Button,new(){Name=button,Exact=true}).ClickAsync();
            Assert.NotNull(redirect);
            await page.GotoAsync("https://localhost"+redirect);
        }
        await page.RouteAsync("**/*",async route=>
        {
            if(new Uri(route.Request.Url).Host!="localhost"){await route.AbortAsync();return;}
            using var request=new HttpRequestMessage(new HttpMethod(route.Request.Method),route.Request.Url);
            if(route.Request.PostDataBuffer is {} body)
            {
                request.Content=new ByteArrayContent(body);
                if(route.Request.Headers.TryGetValue("content-type",out var contentType))request.Content.Headers.TryAddWithoutValidation("Content-Type",contentType);
            }
            using var response=await client.SendAsync(request);
            // Chromium does not re-enter Playwright routing for a fulfilled redirect.
            // Verify the real POST response, then explicitly route the following local GET.
            if(route.Request.Method=="POST" && response.StatusCode==HttpStatusCode.Redirect)
            {
                redirect=response.Headers.Location!.OriginalString;
                Assert.StartsWith("/wallets/",redirect);
                await route.FulfillAsync(new(){Status=200,ContentType="text/html",Body="<html><body>Local TestServer redirect.</body></html>"});return;
            }
            var headers=response.Headers.Concat(response.Content.Headers).Where(h=>!new[]{"Set-Cookie","Content-Length","Transfer-Encoding"}.Contains(h.Key,StringComparer.OrdinalIgnoreCase)).ToDictionary(h=>h.Key,h=>string.Join(",",h.Value),StringComparer.OrdinalIgnoreCase);
            await route.FulfillAsync(new(){Status=(int)response.StatusCode,Headers=headers,BodyBytes=await response.Content.ReadAsByteArrayAsync()});
        });
        var output=Path.Combine(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")!,"screenshots");Directory.CreateDirectory(output);
        await page.GotoAsync("https://localhost/wallets");await page.GetByRole(AriaRole.Heading,new(){Name="Wallet portfolio",Exact=true}).WaitForAsync();
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-empty-desktop.png"),FullPage=true});
        await page.GetByRole(AriaRole.Link,new(){Name="Add wallet",Exact=true}).ClickAsync();
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-add-desktop.png"),FullPage=true});
        Assert.True(await page.EvaluateAsync<bool>("[...document.querySelectorAll('input:not([type=hidden]),select,textarea')].every(x=>document.querySelector('label[for=\"'+x.id+'\"]'))"));
        await page.Locator("#wallet-label").FillAsync("Operating Testnet wallet");await page.Locator("#wallet-address").FillAsync(PortfolioTests.Address);
        await Submit("Register pending wallet");
        await page.GetByRole(AriaRole.Heading,new(){Name="Wallet details",Exact=true}).WaitForAsync();
        Assert.Contains("Unknown",await page.ContentAsync());var walletUrl=page.Url;
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-unknown-desktop.png"),FullPage=true});
        await page.Locator("#quantity-0").FillAsync("0");await Submit("Save opening revision");
        await page.GetByText("XRP drops",new(){Exact=false}).First.WaitForAsync();
        await page.SetViewportSizeAsync(390,844);await page.GotoAsync(walletUrl);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=window.innerWidth"));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-declared-mobile.png"),FullPage=true});
        await Submit("Retire wallet");
        await page.GetByRole(AriaRole.Button,new(){Name="Reactivate pending wallet",Exact=true}).WaitForAsync();
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-retired-mobile.png"),FullPage=true});
        await Submit("Reactivate pending wallet");
        await page.GetByRole(AriaRole.Button,new(){Name="Retire wallet",Exact=true}).WaitForAsync();
        await page.GotoAsync("https://localhost/wallets");Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=window.innerWidth"));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"portfolio-list-mobile.png"),FullPage=true});
        Assert.Equal(0,await page.EvaluateAsync<int>("document.querySelectorAll('script').length"));
    }
    [Fact]
    public async Task HttpForgedOwnerViewerForeignIdsAndMissingAntiforgeryAreRefused()
    {
        var name=await Create("Accountant");using var owner=fixture.Factory.Browser();await HttpSecurityTests.Login(owner,name);
        var id=Guid.NewGuid();var form=new Dictionary<string,string>{{"OperationId",Guid.NewGuid().ToString()},{"WalletId",id.ToString()},{"Action","Register"},{"ExpectedVersion","0"},{"Address",PortfolioTests.Address},{"Label","HTTP wallet"},{"OpeningDate",DateTime.UtcNow.ToString("yyyy-MM-dd")}};
        Assert.Equal(HttpStatusCode.BadRequest,(await owner.PostAsync("/portfolio/change",new FormUrlEncodedContent(form))).StatusCode);
        var forged=new Dictionary<string,string>(form){{"OwnerId","some-other-user"}};
        Assert.Equal(HttpStatusCode.BadRequest,(await HttpSecurityTests.Post(owner,"/wallets/add","/portfolio/change",forged)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect,(await HttpSecurityTests.Post(owner,"/wallets/add","/portfolio/change",form)).StatusCode);
        var details=await owner.GetAsync("/wallets/"+id);
        Assert.True(details.StatusCode==HttpStatusCode.OK,$"Details returned {details.StatusCode}: {await details.Content.ReadAsStringAsync()}");
        using var admin=fixture.Factory.Browser();await HttpSecurityTests.Login(admin,await Create("Administrator"));
        var foreign=await admin.GetStringAsync("/wallets/"+id);var unknown=await admin.GetStringAsync("/wallets/"+Guid.NewGuid());
        Assert.Contains("Wallet unavailable",foreign);Assert.Contains("Wallet unavailable",unknown);Assert.DoesNotContain("HTTP wallet",foreign);
        form["Action"]="Retire";form["ExpectedVersion"]="1";form["OperationId"]=Guid.NewGuid().ToString();form["Balances"]="[]";
        Assert.Equal(HttpStatusCode.BadRequest,(await HttpSecurityTests.Post(admin,"/wallets/add","/portfolio/change",form)).StatusCode);
        using var viewer=fixture.Factory.Browser();await HttpSecurityTests.Login(viewer,await Create("Viewer"));
        Assert.DoesNotContain("Register pending wallet",await viewer.GetStringAsync("/wallets/add"));
        Assert.Equal(HttpStatusCode.Redirect,(await HttpSecurityTests.Post(viewer,"/settings","/portfolio/change",form)).StatusCode);
    }
}
