using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class HttpSecurityTests(WebFixture fixture) : IDisposable
{
    private readonly ReconFactory _factory = fixture.Factory is not null ? new() : throw new InvalidOperationException();
    public void Dispose()=>_factory.Dispose();
    public static async Task<HttpResponseMessage> Post(HttpClient client,string formPage,string action,Dictionary<string,string> values)
    {
        var page=await client.GetAsync(formPage); Assert.Equal(HttpStatusCode.OK,page.StatusCode);
        var body=await page.Content.ReadAsStringAsync();
        var match=Regex.Match(body,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success,"Expected an antiforgery field.");
        values["__RequestVerificationToken"]=WebUtility.HtmlDecode(match.Groups[1].Value);
        if(action.StartsWith("/account/",StringComparison.Ordinal)) action="/auth/"+action[9..];
        return await client.PostAsync(action,new FormUrlEncodedContent(values));
    }
    private async Task<string> Create(string role="Viewer")
    {
        using var scope=_factory.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name="mission015-http-"+Guid.NewGuid().ToString("N"); var user=new ApplicationUser{UserName=name,DisplayName="Test account",IsActive=true};
        Assert.True((await users.CreateAsync(user,WebFixture.Password)).Succeeded); Assert.True((await users.AddToRoleAsync(user,role)).Succeeded); return name;
    }
    public static Task<HttpResponseMessage> Login(HttpClient client,string name,string? returnUrl=null) => Post(client,"/account/login","/account/login",
        new(){["login"]=name,["password"]=WebFixture.Password,["returnUrl"]=returnUrl??"/"});
    [Fact]
    public async Task AnonymousCsrfDisabledRegistrationAndNoFinancialEndpoints()
    {
        using var client=_factory.Browser();
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsync("/auth/login",new FormUrlEncodedContent(new Dictionary<string,string>{{"login","x"},{"password","x"}}))).StatusCode);
        var disabled=await Post(client,"/account/login","/account/register",new(){["login"]="forged",["password"]=WebFixture.Password,["role"]="Administrator"});
        Assert.Equal(HttpStatusCode.NotFound,disabled.StatusCode);
        Assert.DoesNotContain("action=\"/account/register\"",await client.GetStringAsync("/account/register"));
        var name=await Create(); Assert.Equal(HttpStatusCode.Redirect,(await Login(client,name,"//evil.example")).StatusCode);
        var home=await client.GetAsync("/"); Assert.Equal(HttpStatusCode.OK,home.StatusCode);
        var html=await home.Content.ReadAsStringAsync(); Assert.Contains("Illustrative workspace",html); Assert.Contains("Not assessed",html);
        foreach(var path in new[]{"/statements/"+Guid.NewGuid(),"/evidence/"+Guid.NewGuid(),"/.local/mission-014/validation-receipt.json","/api/captures","/api/role-preview"})
            Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(path)).StatusCode);
        Assert.True((await Post(client,"/settings","/samples/change",new())).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.True(home.Headers.CacheControl!.NoStore); Assert.True(home.Headers.Contains("Content-Security-Policy"));
    }
    [Fact]
    public async Task CookiePropertiesLocalRedirectAndCurrentUserProfile()
    {
        var name=await Create(); using var client=_factory.Browser(); var login=await Login(client,name,"https://evil.example");
        Assert.Equal("/",login.Headers.Location!.OriginalString);
        var cookie=login.Headers.GetValues("Set-Cookie").Single(c=>c.StartsWith("__Host-AvklareRecon="));
        Assert.Contains("secure",cookie); Assert.Contains("httponly",cookie); Assert.Contains("samesite=strict",cookie); Assert.DoesNotContain("domain=",cookie);
        var response=await Post(client,"/settings","/account/profile",new(){["displayName"]="<script>alert(1)</script>",["id"]=WebFixture.Login,["role"]="Administrator"});
        Assert.Equal(HttpStatusCode.Redirect,response.StatusCode); var settings=await client.GetStringAsync("/settings");
        Assert.Contains("&lt;script&gt;",settings); Assert.DoesNotContain("<script>alert",settings);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/settings/accounts")).StatusCode);
        using var scope=_factory.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.Equal("<script>alert(1)</script>",(await users.FindByNameAsync(name))!.DisplayName);
        Assert.NotEqual("<script>alert(1)</script>",(await users.FindByNameAsync(WebFixture.Login))!.DisplayName);
    }
    [Fact]
    public async Task PasswordChangeRevokesOtherCookiesAndFailsClosedAfterDisable()
    {
        var name=await Create(); using var first=_factory.Browser(); using var second=_factory.Browser();
        await Login(first,name); await Login(second,name);
        Assert.Equal(HttpStatusCode.OK,(await second.GetAsync("/settings")).StatusCode);
        var changed=await Post(first,"/settings","/account/password",new(){["password"]=WebFixture.Password,["replacement"]=WebFixture.Password+" changed"});
        Assert.Equal(HttpStatusCode.OK,changed.StatusCode); Assert.Equal(HttpStatusCode.Redirect,(await second.GetAsync("/settings")).StatusCode);
        var another=await Create(); using var third=_factory.Browser(); await Login(third,another);
        using(var scope=_factory.Services.CreateScope()) { var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var user=(await users.FindByNameAsync(another))!; user.IsActive=false; Assert.True((await users.UpdateAsync(user)).Succeeded); }
        Assert.Equal(HttpStatusCode.Redirect,(await third.GetAsync("/settings")).StatusCode);
    }
    [Fact]
    public async Task MfaEnrollmentIsNotAnMfaSessionAndActualChallengeEnablesAdministration()
    {
        var name=await Create("Administrator"); using var client=_factory.Browser(); await Login(client,name);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/settings/accounts")).StatusCode);
        var start=await Post(client,"/settings","/account/mfa/start",new(){["password"]=WebFixture.Password});
        Assert.Equal(HttpStatusCode.OK,start.StatusCode);
        var key=WebUtility.HtmlDecode(Regex.Match(await start.Content.ReadAsStringAsync(),"<pre class=\"secret\">([^<]+)</pre>").Groups[1].Value);
        Assert.NotEmpty(key);
        var enabled=await Post(client,"/settings","/account/mfa/enable",new(){["code"]=Totp.Code(key)});
        Assert.Equal(HttpStatusCode.OK,enabled.StatusCode);
        var recoveryCode=WebUtility.HtmlDecode(Regex.Match(await enabled.Content.ReadAsStringAsync(),"<pre class=\"secret\">([^<]+)</pre>").Groups[1].Value).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)[0];
        var signIn=await Login(client,name); Assert.Equal("/account/mfa",signIn.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/settings/accounts")).StatusCode);
        var wrong=((int.Parse(Totp.Code(key))+1)%1_000_000).ToString("D6");
        Assert.Equal(HttpStatusCode.OK,(await Post(client,"/account/mfa","/account/mfa",new(){["code"]=wrong,["method"]="authenticator"})).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/settings/accounts")).StatusCode);
        var verify=await Post(client,"/account/mfa","/account/mfa",new(){["code"]=Totp.Code(key),["method"]="authenticator"});
        Assert.Equal(HttpStatusCode.Redirect,verify.StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/settings/accounts")).StatusCode);
        using var recovery=_factory.Browser(); await Login(recovery,name);
        Assert.Equal(HttpStatusCode.Redirect,(await Post(recovery,"/account/mfa","/account/mfa",new(){["code"]=recoveryCode,["method"]="recovery"})).StatusCode);
        using var reuse=_factory.Browser(); await Login(reuse,name);
        Assert.Equal(HttpStatusCode.OK,(await Post(reuse,"/account/mfa","/account/mfa",new(){["code"]=recoveryCode,["method"]="recovery"})).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect,(await reuse.GetAsync("/settings/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(client,"/settings/accounts","/admin/accounts/create",new(){["login"]="forged-"+Guid.NewGuid().ToString("N"),["displayName"]="forged",["role"]="SuperAdministrator"})).StatusCode);
        // Per-request validation must retain the authenticated MFA claim, not infer it from enrollment.
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/settings/accounts")).StatusCode);
        using var pending=_factory.Browser(); await Login(pending,name);
        using(var scope=_factory.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.UpdateSecurityStampAsync((await users.FindByNameAsync(name))!)).Succeeded);
        }
        Assert.Equal(HttpStatusCode.OK,(await Post(pending,"/account/mfa","/account/mfa",new(){["code"]=Totp.Code(key),["method"]="authenticator"})).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect,(await pending.GetAsync("/settings/accounts")).StatusCode);
    }
    [Fact]
    public async Task RateLimitBoundsAnonymousLoginAttempts()
    {
        using var factory=new ReconFactory(); using var client=factory.Browser();
        var limited=false;
        for(var i=0;i<23;i++)
        {
            var result=await Post(client,"/account/login","/account/login",new(){["login"]="not-an-account",["password"]="invalid"});
            if(result.StatusCode==HttpStatusCode.TooManyRequests) { limited=true; break; }
        }
        Assert.True(limited);
    }
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task CachedSessionFailsClosedAfterKeyPermissionsDrift()
    {
        var name=await Create(); using var client=_factory.Browser(); await Login(client,name);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/settings")).StatusCode);
        var keys=_factory.Services.GetRequiredService<IdentityHosting>().KeyDirectory;
        KeyStorageTests.Rule(keys,KeyStorageTests.BroadRead,true);
        try { Assert.Equal(HttpStatusCode.ServiceUnavailable,(await client.GetAsync("/settings")).StatusCode); }
        finally { KeyStorageTests.Rule(keys,KeyStorageTests.BroadRead,false); }
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/settings")).StatusCode);
    }
    [Fact]
    public async Task ExistingCookieFailsClosedWhenConnectionAuthorizationChanges()
    {
        var name=await Create(); using var client=_factory.Browser(); var login=await Login(client,name);
        var cookie=login.Headers.GetValues("Set-Cookie").Single(c=>c.StartsWith("__Host-AvklareRecon=")).Split(';')[0];
        using var refused=new ReconFactory(new string('a',64)); using var other=refused.Browser(); other.DefaultRequestHeaders.Add("Cookie",cookie);
        Assert.Equal(HttpStatusCode.Redirect,(await other.GetAsync("/settings")).StatusCode);
        using var spoof=new HttpRequestMessage(HttpMethod.Get,"https://localhost/settings"); spoof.Headers.Host="evil.example";
        Assert.Equal(HttpStatusCode.BadRequest,(await client.SendAsync(spoof)).StatusCode);
        using var forwarded=new HttpRequestMessage(HttpMethod.Get,"http://localhost/account/login"); forwarded.Headers.Add("X-Forwarded-Proto","https");
        Assert.Equal(HttpStatusCode.BadRequest,(await client.SendAsync(forwarded)).StatusCode);
    }
    [Fact]
    public async Task FutureRegistrationCapabilityCreatesOnlyInactiveViewerWithoutAutomaticVerification()
    {
        using var configured=_factory.WithWebHostBuilder(b=>b.ConfigureAppConfiguration((_,c)=>c.AddInMemoryCollection(new Dictionary<string,string?>{{"Identity:AllowSelfRegistration","true"}})));
        using var client=configured.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions{BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false});
        var login="mission015-request-"+Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK,(await Post(client,"/account/register","/account/register",new(){["login"]=login,["displayName"]="Pending request",["password"]=WebFixture.Password,["role"]="Administrator",["IsActive"]="true"})).StatusCode);
        using var scope=configured.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var user=(await users.FindByNameAsync(login))!;
        Assert.False(user.IsActive); Assert.False(user.EmailConfirmed); Assert.Equal(new[]{"Viewer"},await users.GetRolesAsync(user));
        Assert.Equal(HttpStatusCode.OK,(await Login(client,login)).StatusCode); // generic failed sign-in, no application cookie
        Assert.Equal(HttpStatusCode.Redirect,(await client.GetAsync("/settings")).StatusCode);
    }
}

// Independent RFC 6238 test helper; production uses Identity's authenticator provider.
internal static class Totp
{
    public static string Code(string base32)
    {
        var buffer=0; var bits=0; var key=new List<byte>(); const string alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        foreach(var c in base32.TrimEnd('=').ToUpperInvariant()) { buffer=(buffer<<5)|alphabet.IndexOf(c); bits+=5; if(bits>=8) { bits-=8; key.Add((byte)(buffer>>bits)); } }
        var counter=BitConverter.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeSeconds()/30); if(BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash=System.Security.Cryptography.HMACSHA1.HashData(key.ToArray(),counter); var offset=hash[^1]&15;
        var value=((hash[offset]&127)<<24)|(hash[offset+1]<<16)|(hash[offset+2]<<8)|hash[offset+3]; return (value%1_000_000).ToString("D6");
    }
}
