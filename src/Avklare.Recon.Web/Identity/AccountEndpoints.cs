using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Avklare.Recon.Web.Components;

namespace Avklare.Recon.Web.Identity;

public static class AccountEndpoints
{
    public static void MapAccounts(this WebApplication app)
    {
        app.MapPost("/auth/login",async (HttpContext http,SignInManager<ApplicationUser> signIn)=>
        {
            var form=await http.Request.ReadFormAsync();
            var result=await signIn.PasswordSignInAsync(form["login"].ToString(),form["password"].ToString(),false,true);
            if (result.RequiresTwoFactor) return Results.LocalRedirect("/account/mfa");
            return result.Succeeded ? Results.LocalRedirect(SafeReturn(form["returnUrl"].ToString())) : Message("Sign-in was not completed. Check your credentials, activation and lockout status.");
        }).AllowAnonymous().RequireRateLimiting("accounts");
        app.MapPost("/auth/mfa",async (HttpContext http,SignInManager<ApplicationUser> signIn)=>
        {
            var form=await http.Request.ReadFormAsync();
            var result=form["method"]=="recovery"
                ? await signIn.TwoFactorRecoveryCodeSignInAsync(form["code"].ToString().Replace(" ",""))
                : await signIn.TwoFactorAuthenticatorSignInAsync(form["code"].ToString().Replace(" ",""),false,false);
            return result.Succeeded ? Results.LocalRedirect("/") : Message("The verification could not be completed.");
        }).AllowAnonymous().RequireRateLimiting("accounts");
        app.MapPost("/auth/logout",async (SignInManager<ApplicationUser> signIn)=>
        { await signIn.SignOutAsync(); return Results.LocalRedirect("/account/login"); });
        app.MapPost("/auth/register",async (HttpContext http,IConfiguration config,AccountService accounts)=>
        {
            if (!config.GetValue<bool>("Identity:AllowSelfRegistration")) return Results.NotFound();
            var form=await http.Request.ReadFormAsync();
            try { await accounts.RegisterPendingAsync(form["login"].ToString(),form["displayName"].ToString(),form["password"].ToString()); }
            catch (AccountRefusedException) { }
            return Message("If the request is eligible, an administrator must verify it and arrange a private activation handoff. No account has been automatically activated.");
        }).AllowAnonymous().RequireRateLimiting("accounts");
        app.MapPost("/auth/activate",async (HttpContext http,AccountService accounts)=>
        {
            var form=await http.Request.ReadFormAsync();
            await accounts.ActivateAsync(form["login"].ToString(),form["token"].ToString(),form["password"].ToString());
            return Message("Account activated. Sign in with your new password.");
        }).AllowAnonymous().RequireRateLimiting("accounts");
        app.MapPost("/auth/profile",async (HttpContext http,AccountService accounts)=>
        { var form=await http.Request.ReadFormAsync(); await accounts.ChangeProfileAsync(http.User,form["displayName"].ToString()); return Results.LocalRedirect("/settings"); });
        app.MapPost("/auth/password",async (HttpContext http,AccountService accounts,SignInManager<ApplicationUser> signIn)=>
        {
            var form=await http.Request.ReadFormAsync(); await accounts.ChangePasswordAsync(http.User,form["password"].ToString(),form["replacement"].ToString());
            await signIn.SignOutAsync(); return Message("Password changed. All existing sessions are revoked; sign in again.");
        }).RequireRateLimiting("accounts");
        app.MapPost("/auth/revoke",async (HttpContext http,AccountService accounts,SignInManager<ApplicationUser> signIn)=>
        { await accounts.RevokeSelfAsync(http.User); await signIn.SignOutAsync(); return Message("All existing sessions are revoked."); });
        app.MapPost("/auth/mfa/start",async (HttpContext http,AccountService accounts)=>
        {
            var form=await http.Request.ReadFormAsync(); var key=await accounts.StartMfaAsync(http.User,form["password"].ToString());
            return new RazorComponentResult<AccountResult>(new { Message="Add this secret to your authenticator, then confirm its current code.",Secret=key,EnableMfa=true });
        }).RequireRateLimiting("accounts");
        app.MapPost("/auth/mfa/enable",async (HttpContext http,AccountService accounts,SignInManager<ApplicationUser> signIn)=>
        {
            var form=await http.Request.ReadFormAsync(); var codes=await accounts.EnableMfaAsync(http.User,form["code"].ToString());
            await signIn.SignOutAsync(); return Message("Authenticator enabled. Save these recovery codes securely; they are shown once. Sign in again with MFA.",string.Join('\n',codes));
        }).RequireRateLimiting("accounts");
        app.MapPost("/auth/mfa/recovery-codes",async (HttpContext http,AccountService accounts,SignInManager<ApplicationUser> signIn)=>
        {
            var form=await http.Request.ReadFormAsync(); var codes=await accounts.RecoveryCodesAsync(http.User,form["password"].ToString(),form["code"].ToString());
            await signIn.SignOutAsync(); return Message("Replacement recovery codes. Previous codes and sessions are revoked.",string.Join('\n',codes));
        }).RequireRateLimiting("accounts");
        app.MapPost("/admin/accounts/create",async (HttpContext http,AccountService accounts)=>
        {
            var form=await http.Request.ReadFormAsync(); var handoff=await accounts.CreateAsync(http.User,form["login"].ToString(),form["displayName"].ToString(),form["role"].ToString());
            return Handoff(handoff);
        }).RequireAuthorization(AccessPolicies.ManageAccounts).RequireRateLimiting("accounts");
        app.MapPost("/admin/accounts/change",async (HttpContext http,AccountService accounts)=>
        {
            var form=await http.Request.ReadFormAsync(); var handoff=await accounts.AdministerAsync(http.User,form["id"].ToString(),form["action"].ToString(),form["role"].ToString());
            return handoff is null ? Results.LocalRedirect("/settings/accounts") : Handoff(handoff);
        }).RequireAuthorization(AccessPolicies.ManageAccounts).RequireRateLimiting("accounts");
    }
    private static IResult Handoff(ManualHandoff handoff) => Message(
        $"Private handoff for {handoff.Login}. Verify the recipient out of band. Supply this token through a secure channel for the activation form; it expires after one hour. No email ownership was verified.",handoff.Token);
    private static IResult Message(string message,string? secret=null) => new RazorComponentResult<AccountResult>(new {Message=message,Secret=secret});
    public static string SafeReturn(string? value) => value is {Length:>0} && value.StartsWith('/') &&
        !value.StartsWith("//",StringComparison.Ordinal) && !value.Contains('\\') && !value.Contains('%') && !value.Any(char.IsControl) ? value : "/";
}
