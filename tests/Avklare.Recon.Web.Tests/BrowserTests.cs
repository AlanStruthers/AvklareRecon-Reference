using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class BrowserTests(WebFixture fixture)
{
    [Fact]
    public async Task DesktopAndMobileScreenshotsFromRealRazorResponses()
    {
        const string login="mission015.reader";
        using(var scope=fixture.Factory.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            if(await users.FindByNameAsync(login) is null)
            {
                var user=new ApplicationUser{UserName=login,DisplayName="Alex Morgan",IsActive=true};
                Assert.True((await users.CreateAsync(user,WebFixture.Password)).Succeeded); Assert.True((await users.AddToRoleAsync(user,"Viewer")).Succeeded);
            }
        }
        using var client=fixture.Factory.Browser(); await HttpSecurityTests.Login(client,login);
        using var playwright=await Playwright.CreateAsync();
        await using var browser=await playwright.Chromium.LaunchAsync(new(){Headless=true,ExecutablePath=@"C:\Program Files\Google\Chrome\Application\chrome.exe"});
        var page=await browser.NewPageAsync(new(){ViewportSize=new(){Width=1440,Height=1000},DeviceScaleFactor=1});
        // Route exclusively to the in-process local TestServer; no hosted application or external request.
        await page.RouteAsync("**/*",async route=>
        {
            if(new Uri(route.Request.Url).Host!="localhost") { await route.AbortAsync(); return; }
            using var request=new HttpRequestMessage(new HttpMethod(route.Request.Method),route.Request.Url);
            if(route.Request.PostDataBuffer is {} body) request.Content=new ByteArrayContent(body);
            using var response=await client.SendAsync(request);
            var headers=response.Headers.Concat(response.Content.Headers).Where(h=>h.Key is not ("Set-Cookie" or "Content-Length" or "Transfer-Encoding"))
                .ToDictionary(h=>h.Key,h=>string.Join(",",h.Value),StringComparer.OrdinalIgnoreCase);
            await route.FulfillAsync(new(){Status=(int)response.StatusCode,Headers=headers,BodyBytes=await response.Content.ReadAsByteArrayAsync()});
        });
        var output=Path.Combine(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")!,"screenshots"); Directory.CreateDirectory(output);
        await page.GotoAsync("https://localhost/"); await page.GetByRole(AriaRole.Heading,new(){Name="Overview",Exact=true}).WaitForAsync();
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"overview-desktop.png"),FullPage=true});
        Assert.Equal(0,await page.EvaluateAsync<int>("document.querySelectorAll('script').length"));
        await page.GotoAsync("https://localhost/settings");
        Assert.True(await page.EvaluateAsync<bool>("(()=>{const ids=[...document.querySelectorAll('[id]')].map(x=>x.id);return new Set(ids).size===ids.length})()"));
        Assert.True(await page.EvaluateAsync<bool>("[...document.querySelectorAll('input:not([type=hidden]),select,textarea')].every(x=>document.querySelector('label[for=\"'+x.id+'\"]'))"));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"settings-desktop.png"),FullPage=true});
        await page.SetViewportSizeAsync(390,844); await page.GotoAsync("https://localhost/");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=window.innerWidth"));
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"overview-mobile.png"),FullPage=true});
        await page.GotoAsync("https://localhost/account/login");
        await page.ScreenshotAsync(new(){Path=Path.Combine(output,"login-mobile.png"),FullPage=true});
    }
}
