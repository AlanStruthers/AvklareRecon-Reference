using Avklare.Recon.Data;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class ReconFactory(string? expectedRelease=null) : WebApplicationFactory<Avklare.Recon.Web.Home>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("LocalValidation");
        builder.ConfigureServices(services=>
        {
            services.RemoveAll<IdentityDatabase>(); services.AddSingleton(SqlFoundation.Runtime(releaseHash:expectedRelease));
            services.RemoveAll<PortfolioDatabase>(); services.AddSingleton(PortfolioTests.Runtime());
            services.RemoveAll<OpeningDatabase>(); services.AddSingleton(PortfolioTests.OpeningRuntime());
        });
    }
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions {AllowAutoRedirect=false,BaseAddress=new Uri("https://localhost"),HandleCookies=true});
}

public sealed class WebFixture : IAsyncLifetime
{
    public ReconFactory Factory {get;private set;}=null!;
    public const string Login="mission015-administrator",Password="Mission 015 local test passphrase!";
    public async Task InitializeAsync()
    {
        await SqlFoundation.InitializeAsync();
        var keys=PrivateStorageFixture.Directory("keys");
        Environment.SetEnvironmentVariable("Identity__PublicOrigin","https://localhost");
        Environment.SetEnvironmentVariable("Identity__KeysDirectory",keys);
        Environment.SetEnvironmentVariable("Identity__ApplicationName","AvklareRecon:Mission015:CorrectionValidation");
        Environment.SetEnvironmentVariable("Identity__KeyProtection","DpapiCurrentUser");
        Environment.SetEnvironmentVariable("Identity__LocalValidation","true");
        Factory=new();
        using var scope=Factory.Services.CreateScope();
        var users=scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        if(await users.FindByNameAsync(Login) is null)
        {
            async Task<bool> Attempt()
            {
                using var contender=Factory.Services.CreateScope();
                try { await contender.ServiceProvider.GetRequiredService<AccountService>().BootstrapAsync(Login,Password); return true; }
                catch(AccountRefusedException) { return false; }
            }
            Assert.Equal(1,(await Task.WhenAll(Attempt(),Attempt())).Count(passed=>passed));
        }
    }
    public async Task DisposeAsync()=>await Factory.DisposeAsync();
}
[CollectionDefinition("web")]
public sealed class WebCollection:ICollectionFixture<WebFixture>;
