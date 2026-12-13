using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Avklare.Recon.Web.Identity;

public sealed class ActiveSignInManager(UserManager<ApplicationUser> users,IHttpContextAccessor accessor,
    IUserClaimsPrincipalFactory<ApplicationUser> claims,IOptions<IdentityOptions> options,
    ILogger<SignInManager<ApplicationUser>> logger,IAuthenticationSchemeProvider schemes,IUserConfirmation<ApplicationUser> confirmation,
    IdentityContext database) : SignInManager<ApplicationUser>(users,accessor,claims,options,logger,schemes,confirmation)
{
    public override async Task<bool> CanSignInAsync(ApplicationUser user) => user.IsActive && await base.CanSignInAsync(user);

    public override async Task<SignInResult> PasswordSignInAsync(ApplicationUser user,string password,bool isPersistent,bool lockoutOnFailure)
    {
        var id=user.Id; var stamp=user.SecurityStamp;
        await using var transaction=await database.Database.BeginTransactionAsync();
        await IdentityAccountLock.AcquireAsync(database);
        var fresh=await UserManager.FindByIdAsync(id);
        var result=fresh is null || fresh.SecurityStamp!=stamp ? SignInResult.Failed
            : await base.PasswordSignInAsync(fresh,password,isPersistent,lockoutOnFailure);
        await transaction.CommitAsync();
        return result;
    }

    public override Task<SignInResult> TwoFactorAuthenticatorSignInAsync(string code,bool isPersistent,bool rememberClient)
        => CompleteChallengeAsync(()=>base.TwoFactorAuthenticatorSignInAsync(code,isPersistent,rememberClient));

    public override Task<SignInResult> TwoFactorRecoveryCodeSignInAsync(string recoveryCode)
        => CompleteChallengeAsync(()=>base.TwoFactorRecoveryCodeSignInAsync(recoveryCode));

    private async Task<SignInResult> CompleteChallengeAsync(Func<Task<SignInResult>> complete)
    {
        await using var transaction=await database.Database.BeginTransactionAsync();
        await IdentityAccountLock.AcquireAsync(database);
        // AuthenticateAsync may return a result cached earlier in this HTTP request. Revalidate
        // its stamp under the account lock even when cookie middleware already validated it.
        var challenge=await Context.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme);
        var user=await ValidateTwoFactorSecurityStampAsync(challenge.Principal);
        if(user is null || !user.IsActive || !user.TwoFactorEnabled)
        {
            await Context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            await transaction.CommitAsync();
            return SignInResult.Failed;
        }
        var result=await complete();
        await transaction.CommitAsync();
        return result;
    }
}
