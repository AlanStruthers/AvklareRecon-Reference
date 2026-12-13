using System.Security.Claims;
using System.Data;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Avklare.Recon.Web.Identity;

public sealed record AccountSummary(string Id,string Login,string DisplayName,bool Active,string Role,bool Mfa);
public sealed record ManualHandoff(string Login,string Token);

public sealed class AccountService(IdentityContext database,UserManager<ApplicationUser> users,SignInManager<ApplicationUser> signIn)
{
    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded) throw new AccountRefusedException();
    }
    private Task LockAsync() => IdentityAccountLock.AcquireAsync(database);
    private Task AuditAsync(string actor,string subject,string action) => database.Database.GetDbConnection().ExecuteAsync(
        "[identity].AppendSecurityEvent",new {ActorUserId=actor,SubjectUserId=subject,Action=action},
        database.Database.CurrentTransaction!.GetDbTransaction(),commandType:CommandType.StoredProcedure);
    private async Task<ApplicationUser> ManagerAsync(ClaimsPrincipal actor)
    {
        if (!AccessPolicies.CanManage(actor)) throw new AccountRefusedException();
        var user=await users.GetUserAsync(actor);
        if (user is null || !user.IsActive || !await users.IsInRoleAsync(user,AccessPolicies.Administrator) ||
            await users.GetSecurityStampAsync(user)!=actor.FindFirstValue("AspNet.Identity.SecurityStamp")) throw new AccountRefusedException();
        return user;
    }
    private async Task ProtectLastAdminAsync(ApplicationUser subject)
    {
        if (subject.IsActive && await users.IsInRoleAsync(subject,AccessPolicies.Administrator) &&
            await (from u in database.Users join r in database.UserRoles on u.Id equals r.UserId
                where u.IsActive && r.RoleId==AccessPolicies.Administrator select u.Id).CountAsync()<=1)
            throw new AccountRefusedException();
    }
    public async Task BootstrapAsync(string login,string password)
    {
        await using var tx=await database.Database.BeginTransactionAsync();
        await LockAsync();
        if (await database.UserRoles.AnyAsync(r=>r.RoleId==AccessPolicies.Administrator)) throw new AccountRefusedException();
        var user=new ApplicationUser {UserName=login,DisplayName=login,IsActive=true};
        Check(await users.CreateAsync(user,password)); Check(await users.AddToRoleAsync(user,AccessPolicies.Administrator));
        // SQL's unique filtered Bootstrap event also prevents repeat bootstrap after role removal.
        await AuditAsync("operator",user.Id,"Bootstrap"); await tx.CommitAsync();
    }
    public async Task<ManualHandoff> CreateAsync(ClaimsPrincipal actor,string login,string displayName,string role)
    {
        if (!AccessPolicies.Roles.Contains(role) || string.IsNullOrWhiteSpace(displayName) || displayName.Length>120) throw new AccountRefusedException();
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var manager=await ManagerAsync(actor);
        var user=new ApplicationUser {UserName=login,DisplayName=displayName,IsActive=false};
        Check(await users.CreateAsync(user)); Check(await users.AddToRoleAsync(user,role));
        await AuditAsync(manager.Id,user.Id,"Created"); var token=await users.GeneratePasswordResetTokenAsync(user);
        await tx.CommitAsync(); return new(login,token);
    }
    public async Task RegisterPendingAsync(string login,string displayName,string password)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length>120) throw new AccountRefusedException();
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync();
        var user=new ApplicationUser {UserName=login,DisplayName=displayName,IsActive=false};
        Check(await users.CreateAsync(user,password)); Check(await users.AddToRoleAsync(user,AccessPolicies.Viewer));
        await AuditAsync(user.Id,user.Id,"Registered"); await tx.CommitAsync();
        // No activation token is returned. An MFA administrator must verify the request and hand it off.
    }
    public async Task ActivateAsync(string login,string token,string password)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync();
        var user=await users.FindByNameAsync(login) ?? throw new AccountRefusedException();
        if (user.IsActive) throw new AccountRefusedException();
        Check(await users.ResetPasswordAsync(user,token,password)); user.IsActive=true; Check(await users.UpdateAsync(user));
        await AuditAsync(user.Id,user.Id,"Activated"); await tx.CommitAsync();
    }
    public async Task<ManualHandoff?> AdministerAsync(ClaimsPrincipal actor,string id,string action,string? role)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var manager=await ManagerAsync(actor);
        var user=await users.FindByIdAsync(id) ?? throw new AccountRefusedException();
        ManualHandoff? handoff=null;
        switch(action)
        {
            case "disable": await ProtectLastAdminAsync(user); user.IsActive=false; Check(await users.UpdateAsync(user)); break;
            case "role":
                if (role is null || !AccessPolicies.Roles.Contains(role)) throw new AccountRefusedException();
                if (role!=AccessPolicies.Administrator) await ProtectLastAdminAsync(user);
                Check(await users.RemoveFromRolesAsync(user,await users.GetRolesAsync(user))); Check(await users.AddToRoleAsync(user,role)); break;
            case "recover":
                await ProtectLastAdminAsync(user); handoff=await RecoverCoreAsync(user); break;
            case "revoke": break;
            default: throw new AccountRefusedException();
        }
        Check(await users.UpdateSecurityStampAsync(user));
        if (action=="recover") handoff=new(user.UserName!,await users.GeneratePasswordResetTokenAsync(user));
        await AuditAsync(manager.Id,user.Id,action switch {"disable"=>"Disabled","role"=>"RoleChanged","recover"=>"Recovered",_=>"Revoked"});
        await tx.CommitAsync(); return handoff;
    }
    private async Task<ManualHandoff> RecoverCoreAsync(ApplicationUser user)
    {
        user.IsActive=false; Check(await users.UpdateAsync(user));
        Check(await users.SetTwoFactorEnabledAsync(user,false)); Check(await users.ResetAuthenticatorKeyAsync(user));
        await users.GenerateNewTwoFactorRecoveryCodesAsync(user,0);
        Check(await users.UpdateSecurityStampAsync(user));
        return new(user.UserName!,await users.GeneratePasswordResetTokenAsync(user));
    }
    public async Task<ManualHandoff> OperatorRecoveryAsync(string login)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync();
        var user=await users.FindByNameAsync(login) ?? throw new AccountRefusedException();
        var result=await RecoverCoreAsync(user); await AuditAsync("operator",user.Id,"Recovered"); await tx.CommitAsync(); return result;
    }
    private async Task<ApplicationUser> SelfAsync(ClaimsPrincipal actor)
    {
        var user=await users.GetUserAsync(actor);
        if (!AccessPolicies.IsActive(actor) || user is null || !user.IsActive ||
            await users.GetSecurityStampAsync(user)!=actor.FindFirstValue("AspNet.Identity.SecurityStamp")) throw new AccountRefusedException();
        return user;
    }
    public async Task ChangeProfileAsync(ClaimsPrincipal actor,string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length>120) throw new AccountRefusedException();
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        user.DisplayName=displayName; Check(await users.UpdateAsync(user)); await AuditAsync(user.Id,user.Id,"ProfileChanged"); await tx.CommitAsync();
    }
    public async Task ChangePasswordAsync(ClaimsPrincipal actor,string password,string replacement)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        Check(await users.ChangePasswordAsync(user,password,replacement));
        await AuditAsync(user.Id,user.Id,"PasswordChanged"); await tx.CommitAsync();
    }
    public async Task RevokeSelfAsync(ClaimsPrincipal actor)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        Check(await users.UpdateSecurityStampAsync(user)); await AuditAsync(user.Id,user.Id,"Revoked"); await tx.CommitAsync();
    }
    public async Task<string> StartMfaAsync(ClaimsPrincipal actor,string password)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        if (user.TwoFactorEnabled || !await users.CheckPasswordAsync(user,password)) throw new AccountRefusedException();
        // Only initial enrollment; an enabled authenticator is never replaced through this path.
        var key=await users.GetAuthenticatorKeyAsync(user);
        if (key is null) { Check(await users.ResetAuthenticatorKeyAsync(user)); key=await users.GetAuthenticatorKeyAsync(user); }
        // Reissue only inside the same verified password/account transaction. Refreshing
        // outside this boundary could adopt a stamp changed by a concurrent revocation.
        await signIn.SignInWithClaimsAsync(user,false,[new Claim("amr","pwd")]);
        await tx.CommitAsync(); return key!;
    }
    public async Task<string[]> EnableMfaAsync(ClaimsPrincipal actor,string code)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        if (user.TwoFactorEnabled || !await users.VerifyTwoFactorTokenAsync(user,TokenOptions.DefaultAuthenticatorProvider,code.Replace(" ",""))) throw new AccountRefusedException();
        Check(await users.SetTwoFactorEnabledAsync(user,true)); var codes=(await users.GenerateNewTwoFactorRecoveryCodesAsync(user,10))!.ToArray();
        Check(await users.UpdateSecurityStampAsync(user)); await AuditAsync(user.Id,user.Id,"MfaEnabled"); await tx.CommitAsync(); return codes;
    }
    public async Task<string[]> RecoveryCodesAsync(ClaimsPrincipal actor,string password,string code)
    {
        await using var tx=await database.Database.BeginTransactionAsync(); await LockAsync(); var user=await SelfAsync(actor);
        if (!user.TwoFactorEnabled || !await users.CheckPasswordAsync(user,password) || !await users.VerifyTwoFactorTokenAsync(user,TokenOptions.DefaultAuthenticatorProvider,code)) throw new AccountRefusedException();
        var codes=(await users.GenerateNewTwoFactorRecoveryCodesAsync(user,10))!.ToArray();
        Check(await users.UpdateSecurityStampAsync(user)); await AuditAsync(user.Id,user.Id,"RecoveryCodes"); await tx.CommitAsync(); return codes;
    }
    public async Task<AccountSummary[]> ListAsync(ClaimsPrincipal actor)
    {
        await ManagerAsync(actor);
        return await (from u in database.Users join r in database.UserRoles on u.Id equals r.UserId
            orderby u.UserName select new AccountSummary(u.Id,u.UserName!,u.DisplayName,u.IsActive,r.RoleId,u.TwoFactorEnabled)).ToArrayAsync();
    }
}
public sealed class AccountRefusedException : Exception;
