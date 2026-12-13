using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Avklare.Recon.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Avklare.Recon.Web.Identity;

public sealed record IdentityHosting(Uri Origin,string KeyDirectory,string ApplicationName,string KeyProtection,string? Certificate,bool LocalValidation)
{
    public static IdentityHosting Read(IConfiguration config,string contentRoot,string? webRoot=null)
    {
        var origin=config["Identity:PublicOrigin"];
        var directory=config["Identity:KeysDirectory"] ?? "";
        var application=config["Identity:ApplicationName"] ?? "";
        var protection=config["Identity:KeyProtection"] ?? "";
        var local=config.GetValue<bool>("Identity:LocalValidation");
        if (!Uri.TryCreate(origin,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.AbsolutePath!="/" || uri.Query.Length!=0 || uri.Fragment.Length!=0 || uri.UserInfo.Length!=0 ||
            !Path.IsPathFullyQualified(directory) || directory.StartsWith('\\') || directory[2..].Contains(':') || !Directory.Exists(directory) || application.Length<8 ||
            protection is not ("DpapiCurrentUser" or "Certificate") ||
            protection=="DpapiCurrentUser" && (!OperatingSystem.IsWindows() || !local || !uri.IsLoopback) ||
            protection=="Certificate" && string.IsNullOrWhiteSpace(config["Identity:KeyCertificateThumbprint"]) ||
            config["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]?.Equals("true",StringComparison.OrdinalIgnoreCase)==true)
            throw new InvalidOperationException("Set the Identity HTTPS origin, protected key directory, application name and key protection. Loopback DPAPI requires Identity:LocalValidation=true. Blanket proxy trust is refused.");
        using var access=KeyStoragePolicy.OpenChecked(directory,contentRoot,webRoot:webRoot);
        return new(uri,access.Directory,application,protection,config["Identity:KeyCertificateThumbprint"],local);
    }
}
public static class IdentityHostingExtensions
{
    public static IdentityHosting AddReconIdentity(this WebApplicationBuilder builder)
    {
        var settings=IdentityHosting.Read(builder.Configuration,builder.Environment.ContentRootPath,builder.Environment.WebRootPath);
        builder.Configuration["AllowedHosts"]=settings.Origin.Host;
        var keys=builder.Services.AddDataProtection().SetApplicationName(settings.ApplicationName);
        builder.Services.AddOptions<KeyManagementOptions>().Configure<ILoggerFactory>((options,logger)=>
            options.XmlRepository=new CheckedKeyRepository(settings.KeyDirectory,builder.Environment.ContentRootPath,logger,builder.Environment.WebRootPath));
        if (settings.KeyProtection=="DpapiCurrentUser" && OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi();
        else
        {
            using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser); store.Open(OpenFlags.ReadOnly);
            var cert=store.Certificates.Find(X509FindType.FindByThumbprint,settings.Certificate!,false).OfType<X509Certificate2>().Single();
            if (!cert.HasPrivateKey || DateTime.UtcNow<cert.NotBefore.ToUniversalTime() || DateTime.UtcNow>=cert.NotAfter.ToUniversalTime())
                throw new InvalidOperationException("A valid private key protection certificate is required.");
            keys.ProtectKeysWithCertificate(cert);
        }
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(sp=>
        {
            if (sp.GetService<WebSqlConfiguration>() is { } web)
                return new IdentityDatabase(web.Connection, web.Authorization);
            var config=sp.GetRequiredService<IConfiguration>();
            return new IdentityDatabase(config["Identity:Sql"] ?? "",new IdentityAuthorization(
                config["Identity:Endpoint"] ?? "",config["Identity:Server"] ?? "",config["Identity:Database"] ?? "",
                config["Identity:Principal"] ?? "",config["Identity:ReleaseHash"] ?? "",settings.LocalValidation));
        });
        builder.Services.AddScoped<IdentityConnectionGuard>();
        builder.Services.AddDbContext<IdentityContext>((sp,options)=>options
            .UseSqlServer(sp.GetRequiredService<IdentityDatabase>().CreateConnection(),contextOwnsConnection:true)
            .AddInterceptors(sp.GetRequiredService<IdentityConnectionGuard>()));
        builder.Services.AddIdentity<ApplicationUser,IdentityRole>(options=>
        {
            options.Password.RequiredLength=15; options.Password.RequireDigit=false;
            options.Password.RequireLowercase=false; options.Password.RequireUppercase=false; options.Password.RequireNonAlphanumeric=false;
            options.Lockout.AllowedForNewUsers=true; options.Lockout.MaxFailedAccessAttempts=5; options.Lockout.DefaultLockoutTimeSpan=TimeSpan.FromMinutes(15);
            options.User.RequireUniqueEmail=false;
        }).AddEntityFrameworkStores<IdentityContext>().AddDefaultTokenProviders().AddSignInManager<ActiveSignInManager>()
            .AddClaimsPrincipalFactory<AccountClaims>();
        builder.Services.Configure<DataProtectionTokenProviderOptions>(o=>o.TokenLifespan=TimeSpan.FromHours(1));
        builder.Services.ConfigureApplicationCookie(o=>
        {
            Secure(o,"__Host-AvklareRecon"); o.LoginPath="/account/login"; o.AccessDeniedPath="/account/denied";
            o.ExpireTimeSpan=TimeSpan.FromMinutes(30); o.SlidingExpiration=false;
            o.Events.OnValidatePrincipal=ValidateSessionAsync;
        });
        builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme,o=>
        {
            Secure(o,"__Host-AvklareRecon-Mfa"); o.ExpireTimeSpan=TimeSpan.FromMinutes(5);
            o.Events.OnSigningIn=async context=>
            {
                var users=context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
                var user=await users.FindByIdAsync(context.Principal!.Identity!.Name!);
                if(user is null || !user.IsActive || !user.TwoFactorEnabled) throw new AccountRefusedException();
                ((ClaimsIdentity)context.Principal.Identity).AddClaim(new Claim(users.Options.ClaimsIdentity.SecurityStampClaimType,await users.GetSecurityStampAsync(user)));
            };
            o.Events.OnValidatePrincipal=ValidateChallengeAsync;
        });
        builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorRememberMeScheme,o=>Secure(o,"__Host-AvklareRecon-Remember"));
        builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.ExternalScheme,o=>Secure(o,"__Host-AvklareRecon-External"));
        builder.Services.AddAntiforgery(o=> { o.Cookie.Name="__Host-AvklareRecon-Csrf"; o.Cookie.SecurePolicy=CookieSecurePolicy.Always; o.Cookie.HttpOnly=true; o.Cookie.SameSite=SameSiteMode.Strict; });
        builder.Services.AddAuthorization(AccessPolicies.Register);
        builder.Services.AddScoped<IAuthorizationHandler,OwnershipHandler>();
        builder.Services.AddScoped<AccountService>();
        builder.Services.AddCascadingAuthenticationState();
        return settings;
    }
    private static void Secure(CookieAuthenticationOptions options,string name)
    {
        options.Cookie.Name=name; options.Cookie.HttpOnly=true; options.Cookie.SecurePolicy=CookieSecurePolicy.Always;
        options.Cookie.SameSite=SameSiteMode.Strict; options.Cookie.Path="/"; options.Cookie.Domain=null;
    }
    private static async Task ValidateSessionAsync(CookieValidatePrincipalContext context)
    {
        try
        {
            var signIn=context.HttpContext.RequestServices.GetRequiredService<SignInManager<ApplicationUser>>();
            var user=await signIn.ValidateSecurityStampAsync(context.Principal);
            var roles=user is null ? [] : (await signIn.UserManager.GetRolesAsync(user)).ToArray();
            if (user is not null && user.IsActive && roles.Length==1 && AccessPolicies.Roles.Contains(roles[0]) &&
                context.Principal!.FindAll(ClaimTypes.Role).Select(c=>c.Value).SequenceEqual(roles)) return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("IdentitySession")
                .LogWarning("Identity session validation refused ({FailureType}).",ex.GetType().Name);
        }
        context.RejectPrincipal(); await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
    }
    private static async Task ValidateChallengeAsync(CookieValidatePrincipalContext context)
    {
        try
        {
            var signIn=context.HttpContext.RequestServices.GetRequiredService<SignInManager<ApplicationUser>>();
            var user=await signIn.ValidateTwoFactorSecurityStampAsync(context.Principal);
            if(user is not null && user.IsActive && user.TwoFactorEnabled) return;
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("IdentityChallenge")
                .LogWarning("Identity challenge validation refused ({FailureType}).",ex.GetType().Name);
        }
        context.RejectPrincipal(); await context.HttpContext.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
    }
}
