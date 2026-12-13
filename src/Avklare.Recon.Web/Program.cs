using System.Net;
using System.Threading.RateLimiting;
using Avklare.Recon.Web.Demonstration;
using Avklare.Recon.Web.Identity;
using Avklare.Recon.Web.Portfolio;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

if (args is ["--generate-demo-camt053", var schemaPath, var outputDirectory])
{
    NativeXrpSampleFiles.Generate(schemaPath, outputDirectory);
    return;
}

if (args is ["--describe-identity-schema"])
{
    using var context=new IdentityContext(new DbContextOptionsBuilder<IdentityContext>().UseSqlServer("Server=unused;Database=unused;Integrated Security=true").Options);
    Console.Write(context.Database.GenerateCreateScript()); return;
}
if (args.FirstOrDefault() == "--c2-managed-funding")
{
    Environment.ExitCode = await ControlledFundingCommand.RunAsync(args);
    return;
}
var builder=WebApplication.CreateBuilder(args);
WebSqlConfiguration? webSql;
try { webSql = WebSqlConfiguration.Read(builder.Configuration, builder.Environment); }
catch (InvalidOperationException error)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
    return;
}
if (webSql is not null) builder.Services.AddSingleton(webSql);
builder.Services.AddRazorComponents();
builder.Services.AddSingleton<PrivateDemoSandbox>();
var settings=builder.AddReconIdentity();
builder.AddPortfolio();
builder.AddOpeningObservations();
builder.AddManagedWallets();
builder.Services.Configure<FormOptions>(o=> { o.ValueLengthLimit=8192; o.ValueCountLimit=64; o.MultipartBodyLengthLimit=16384; });
builder.WebHost.ConfigureKestrel(o=>o.Limits.MaxRequestBodySize=16384);
builder.Services.AddRateLimiter(o=>
{
    o.RejectionStatusCode=429;
    o.AddPolicy("accounts",http=>RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _=>new FixedWindowRateLimiterOptions {PermitLimit=20,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true}));
});
var proxies=builder.Configuration.GetSection("Identity:KnownProxies").Get<string[]>() ?? [];
if (proxies.Length>0) builder.Services.Configure<ForwardedHeadersOptions>(o=>
{
    o.ForwardedHeaders=ForwardedHeaders.XForwardedFor|ForwardedHeaders.XForwardedProto;
    o.ForwardLimit=proxies.Length;
    foreach(var proxy in proxies) o.KnownProxies.Add(IPAddress.Parse(proxy));
    o.AllowedHosts.Add(settings.Origin.Host);
});
var app=builder.Build();
if (webSql is not null)
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await webSql.VerifyAsync(timeout.Token);
    }
    catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
    {
        Console.Error.WriteLine(error is OperationCanceledException ? "Web SQL startup check timed out." : error.Message);
        Environment.ExitCode = 1;
        return;
    }
}
if (args.Length==2 && args[0] is "--bootstrap-admin" or "--recover-account")
{
    try
    {
        using var scope=app.Services.CreateScope(); var accounts=scope.ServiceProvider.GetRequiredService<AccountService>();
        if (args[0]=="--bootstrap-admin")
        {
            Console.Write("New administrator password (hidden): ");
            if (Console.IsInputRedirected) throw new InvalidOperationException("Use an interactive private operator console.");
            var password=new System.Text.StringBuilder();
            while(true) { var key=Console.ReadKey(true); if(key.Key==ConsoleKey.Enter) break; if(key.Key==ConsoleKey.Backspace) { if(password.Length>0) password.Length--; } else if(!char.IsControl(key.KeyChar)) password.Append(key.KeyChar); }
            Console.WriteLine(); await accounts.BootstrapAsync(args[1],password.ToString());
            Console.WriteLine("Administrator created. Enroll an authenticator before account administration.");
        }
        else
        {
            if (Console.IsOutputRedirected) throw new InvalidOperationException("Recovery requires a private interactive console; never redirect the handoff to logs.");
            var handoff=await accounts.OperatorRecoveryAsync(args[1]);
            Console.WriteLine("Private manual activation token for "+handoff.Login+" (expires in one hour):"); Console.WriteLine(handoff.Token);
        }
    }
    catch(Exception ex) { Console.Error.WriteLine("Account operation refused ("+ex.GetType().Name+")."); Environment.ExitCode=1; }
    return;
}
if (proxies.Length>0) app.UseForwardedHeaders();
app.Use(async (http,next)=>
{
    http.Response.Headers.CacheControl="no-store";
    http.Response.Headers["Referrer-Policy"]="no-referrer";
    http.Response.Headers["X-Content-Type-Options"]="nosniff";
    http.Response.Headers["Content-Security-Policy"]="default-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";
    if (!http.Request.Host.Host.Equals(settings.Origin.Host,StringComparison.OrdinalIgnoreCase) || http.Request.Scheme!="https")
    { http.Response.StatusCode=400; return; }
    try
    {
        using var keyAccess=KeyStoragePolicy.OpenChecked(settings.KeyDirectory,app.Environment.ContentRootPath,webRoot:app.Environment.WebRootPath);
        await next(http);
    }
    catch(Exception ex) when (!http.Response.HasStarted && ex is not OperationCanceledException)
    {
        http.Response.Clear(); http.Response.StatusCode=ex is AccountRefusedException or AntiforgeryValidationException ? 400 : 503;
        http.Response.Headers.CacheControl="no-store"; http.Response.Headers["Referrer-Policy"]="no-referrer";
        app.Logger.LogWarning("Request refused ({FailureType}).",ex.GetType().Name);
        await http.Response.WriteAsync("The request could not be completed safely. Check your input or contact the operator. No diagnostic secrets are shown.");
    }
});
app.UseHsts(); app.MapStaticAssets().AllowAnonymous();
app.MapPrivateDemoSandbox(settings.Origin.IsLoopback && proxies.Length == 0);
app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter(); app.UseAntiforgery();
app.Use(async (http,next)=>
{
    if (HttpMethods.IsPost(http.Request.Method)) await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
    await next(http);
});
app.MapAccounts(); app.MapPortfolio(); app.MapOpeningObservations(); app.MapManagedWallets(); app.MapGuidedDemo();
app.MapReconciliationSampleDownload();
app.MapRazorComponents<Avklare.Recon.Web.Home>(); app.Run();

public partial class Program;
