using System.Security.Claims;
using Avklare.Recon.Web.Identity;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class RevocationTests(WebFixture fixture)
{
    private sealed class Session : IDisposable
    {
        private readonly IServiceScope scope;
        public IServiceProvider Services=>scope.ServiceProvider;
        public DefaultHttpContext Http {get;}
        public UserManager<ApplicationUser> Users=>Services.GetRequiredService<UserManager<ApplicationUser>>();
        public SignInManager<ApplicationUser> SignIn=>Services.GetRequiredService<SignInManager<ApplicationUser>>();
        public AccountService Accounts=>Services.GetRequiredService<AccountService>();
        public Session(IServiceProvider services,string? cookies=null)
        {
            scope=services.CreateScope(); Http=new(){RequestServices=Services};
            Http.Request.Scheme="https"; Http.Request.Host=new("localhost"); Http.Response.Body=new MemoryStream();
            if(cookies is not null) Http.Request.Headers.Cookie=cookies;
            SignIn.Context=Http;
        }
        public string Cookies=>string.Join("; ",Http.Response.Headers.SetCookie.Select(c=>c!.Split(';')[0]));
        public void Dispose()=>scope.Dispose();
    }
    private async Task<ApplicationUser> Create(bool mfa=false)
    {
        using var session=new Session(fixture.Factory.Services);
        var user=new ApplicationUser{UserName="mission015-revocation-"+Guid.NewGuid().ToString("N"),DisplayName="Revocation test",IsActive=true};
        Assert.True((await session.Users.CreateAsync(user,WebFixture.Password)).Succeeded);
        Assert.True((await session.Users.AddToRoleAsync(user,"Viewer")).Succeeded);
        if(mfa)
        {
            Assert.True((await session.Users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            Assert.True((await session.Users.SetTwoFactorEnabledAsync(user,true)).Succeeded);
        }
        return user;
    }
    private async Task Revoke(ApplicationUser user,string action)
    {
        using var session=new Session(fixture.Factory.Services);
        var admin=(await session.Users.FindByNameAsync(WebFixture.Login))!;
        var actor=PolicyTests.Actor(admin.Id,"Administrator",true,admin.SecurityStamp);
        await session.Accounts.AdministerAsync(actor,user.Id,action,action=="role" ? "Accountant" : null);
    }

    [Theory]
    [InlineData("password")] [InlineData("recover")] [InlineData("stamp")]
    public async Task PasswordAuthenticationReloadsAfterWaitingForConcurrentRevocation(string change)
    {
        var user=await Create(); using var attempt=new Session(fixture.Factory.Services);
        var stale=(await attempt.Users.FindByIdAsync(user.Id))!;
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await using var transaction=(SqlTransaction)await admin.BeginTransactionAsync();
        await admin.ExecuteAsync("EXEC [identity].LockAdministration",transaction:transaction);
        var result=attempt.SignIn.PasswordSignInAsync(stale,WebFixture.Password,false,true);
        Assert.False(result.IsCompleted); // the account boundary is held by the revoking transaction
        await admin.ExecuteAsync(change switch {
            "recover"=>"UPDATE [identity].AspNetUsers SET IsActive=0,SecurityStamp=@stamp WHERE Id=@id",
            "password"=>"UPDATE [identity].AspNetUsers SET PasswordHash=@hash,SecurityStamp=@stamp WHERE Id=@id",
            _=>"UPDATE [identity].AspNetUsers SET SecurityStamp=@stamp WHERE Id=@id"},
            new{id=user.Id,stamp=Guid.NewGuid().ToString(),hash=attempt.Users.PasswordHasher.HashPassword(user,WebFixture.Password+" replaced")},transaction);
        await transaction.CommitAsync();
        Assert.False((await result.WaitAsync(TimeSpan.FromSeconds(20))).Succeeded);
        Assert.DoesNotContain("__Host-AvklareRecon=",attempt.Cookies);
    }

    [Theory]
    [InlineData("revoke",false)] [InlineData("revoke",true)]
    [InlineData("recover",false)] [InlineData("recover",true)]
    [InlineData("role",false)] [InlineData("role",true)]
    public async Task CachedPendingMfaCannotAdoptNewSecurityStamp(string action,bool recovery)
    {
        var user=await Create(true); string key,code,cookie;
        using(var session=new Session(fixture.Factory.Services))
        {
            var current=(await session.Users.FindByIdAsync(user.Id))!;
            key=(await session.Users.GetAuthenticatorKeyAsync(current))!;
            code=(await session.Users.GenerateNewTwoFactorRecoveryCodesAsync(current,2))!.First();
            Assert.True((await session.SignIn.PasswordSignInAsync(user.UserName!,WebFixture.Password,false,true)).RequiresTwoFactor);
            cookie=session.Cookies;
        }
        using var pending=new Session(fixture.Factory.Services,cookie);
        Assert.True((await pending.Http.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Succeeded);
        Assert.NotNull(await pending.SignIn.GetTwoFactorAuthenticationUserAsync());
        await Revoke(user,action);
        var result=recovery ? await pending.SignIn.TwoFactorRecoveryCodeSignInAsync(code)
            : await pending.SignIn.TwoFactorAuthenticatorSignInAsync(Totp.Code(key),false,false);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("__Host-AvklareRecon=",pending.Cookies);
    }

    [Fact]
    public async Task StaleTrackedSelfAndAdministratorCannotRefreshOrMutateAfterRevocation()
    {
        var user=await Create(); using var stale=new Session(fixture.Factory.Services);
        var tracked=(await stale.Users.FindByIdAsync(user.Id))!;
        var actor=PolicyTests.Actor(user.Id,"Viewer",false,tracked.SecurityStamp);
        await Revoke(user,"revoke");
        await Assert.ThrowsAsync<AccountRefusedException>(()=>stale.Accounts.StartMfaAsync(actor,WebFixture.Password));
        await Assert.ThrowsAsync<AccountRefusedException>(()=>stale.Accounts.ChangeProfileAsync(actor,"Stale write"));
        var administrator=await Create();
        using(var promote=new Session(fixture.Factory.Services))
        {
            var current=(await promote.Users.FindByIdAsync(administrator.Id))!;
            Assert.True((await promote.Users.RemoveFromRoleAsync(current,"Viewer")).Succeeded);
            Assert.True((await promote.Users.AddToRoleAsync(current,"Administrator")).Succeeded);
        }
        using var oldAdmin=new Session(fixture.Factory.Services);
        var old=(await oldAdmin.Users.FindByIdAsync(administrator.Id))!;
        var oldActor=PolicyTests.Actor(old.Id,"Administrator",true,old.SecurityStamp);
        await Revoke(administrator,"role");
        await Assert.ThrowsAsync<AccountRefusedException>(()=>oldAdmin.Accounts.CreateAsync(oldActor,"refused-"+Guid.NewGuid().ToString("N"),"Refused","Viewer"));
    }

    [Fact]
    public async Task ConcurrentRecoveryCodeCompletionSucceedsOnlyOnce()
    {
        var user=await Create(true); string code,cookie;
        using(var session=new Session(fixture.Factory.Services))
        {
            var current=(await session.Users.FindByIdAsync(user.Id))!;
            code=(await session.Users.GenerateNewTwoFactorRecoveryCodesAsync(current,2))!.First();
            Assert.True((await session.SignIn.PasswordSignInAsync(user.UserName!,WebFixture.Password,false,true)).RequiresTwoFactor);
            cookie=session.Cookies;
        }
        using var first=new Session(fixture.Factory.Services,cookie); using var second=new Session(fixture.Factory.Services,cookie);
        Assert.True((await first.Http.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Succeeded);
        Assert.True((await second.Http.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Succeeded);
        var results=await Task.WhenAll(first.SignIn.TwoFactorRecoveryCodeSignInAsync(code),second.SignIn.TwoFactorRecoveryCodeSignInAsync(code));
        Assert.Single(results,result=>result.Succeeded);
    }
    [Fact]
    public async Task UserManagerDeletionIsDeniedAndIdentityRemainsAvailableForDisableAndRecovery()
    {
        var user=await Create();
        using(var session=new Session(fixture.Factory.Services))
        {
            var current=(await session.Users.FindByIdAsync(user.Id))!;
            var error=await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(()=>session.Users.DeleteAsync(current));
            Assert.Equal(229,Assert.IsType<SqlException>(error.InnerException).Number);
        }
        await Revoke(user,"disable");
        using(var session=new Session(fixture.Factory.Services)) Assert.False((await session.Users.FindByIdAsync(user.Id))!.IsActive);
        await Revoke(user,"recover");
        using(var session=new Session(fixture.Factory.Services)) Assert.NotNull(await session.Users.FindByIdAsync(user.Id));
    }
}
