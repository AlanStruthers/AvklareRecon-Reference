using System.Security.Claims;
using Avklare.Recon.Data;
using Avklare.Recon.Web.Identity;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed class AccountPersistenceTests(WebFixture fixture)
{
    private async Task<ClaimsPrincipal> Administrator()
    {
        using var scope=fixture.Factory.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var admin=(await users.FindByNameAsync(WebFixture.Login))!;
        return PolicyTests.Actor(admin.Id,"Administrator",true,await users.GetSecurityStampAsync(admin));
    }
    private async Task<ApplicationUser> User(string role="Viewer")
    {
        using var scope=fixture.Factory.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user=new ApplicationUser {UserName="mission015-persistence-"+Guid.NewGuid().ToString("N"),DisplayName="Persistence test",IsActive=true};
        Assert.True((await users.CreateAsync(user,WebFixture.Password)).Succeeded); Assert.True((await users.AddToRoleAsync(user,role)).Succeeded); return user;
    }
    [Fact]
    public async Task ManualActivationRecoveryTokenReuseAndExpiry()
    {
        var actor=await Administrator(); var login="mission015-manual-"+Guid.NewGuid().ToString("N"); ManualHandoff handoff;
        using(var scope=fixture.Factory.Services.CreateScope()) handoff=await scope.ServiceProvider.GetRequiredService<AccountService>().CreateAsync(actor,login,"Manual activation","Accountant");
        using(var scope=fixture.Factory.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var pending=(await users.FindByNameAsync(login))!;
            Assert.False(pending.IsActive); Assert.False(pending.EmailConfirmed); Assert.Null(pending.PasswordHash);
            await scope.ServiceProvider.GetRequiredService<AccountService>().ActivateAsync(login,handoff.Token,WebFixture.Password);
        }
        using(var scope=fixture.Factory.Services.CreateScope()) await Assert.ThrowsAsync<AccountRefusedException>(()=>scope.ServiceProvider.GetRequiredService<AccountService>().ActivateAsync(login,handoff.Token,WebFixture.Password));
        using(var scope=fixture.Factory.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var active=(await users.FindByNameAsync(login))!;
            Assert.True(active.IsActive); Assert.True(await users.CheckPasswordAsync(active,WebFixture.Password));
            var recovered=await scope.ServiceProvider.GetRequiredService<AccountService>().AdministerAsync(actor,active.Id,"recover",null);
            Assert.NotNull(recovered); handoff=recovered!;
        }
        var options=fixture.Factory.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value; var prior=options.TokenLifespan;
        try
        {
            options.TokenLifespan=TimeSpan.FromSeconds(-1);
            using var scope=fixture.Factory.Services.CreateScope();
            await Assert.ThrowsAsync<AccountRefusedException>(()=>scope.ServiceProvider.GetRequiredService<AccountService>().ActivateAsync(login,handoff.Token,WebFixture.Password));
        }
        finally { options.TokenLifespan=prior; }
        using(var scope=fixture.Factory.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<AccountService>().ActivateAsync(login,handoff.Token,WebFixture.Password+" recovered");
        using(var scope=fixture.Factory.Services.CreateScope()) await Assert.ThrowsAsync<AccountRefusedException>(()=>scope.ServiceProvider.GetRequiredService<AccountService>().BootstrapAsync("repeat-bootstrap",WebFixture.Password));
    }
    [Fact]
    public async Task ConcurrencyUniquenessLockoutAndAuditPersistence()
    {
        var user=await User(); using var first=fixture.Factory.Services.CreateScope(); using var second=fixture.Factory.Services.CreateScope();
        var a=first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var b=second.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var one=(await a.FindByIdAsync(user.Id))!; var two=(await b.FindByIdAsync(user.Id))!;
        one.DisplayName="First version"; Assert.True((await a.UpdateAsync(one)).Succeeded);
        two.DisplayName="Stale version"; Assert.False((await b.UpdateAsync(two)).Succeeded);
        var duplicate=new ApplicationUser{UserName=user.UserName,DisplayName="Duplicate"}; Assert.False((await a.CreateAsync(duplicate,WebFixture.Password)).Succeeded);
        for(var i=0;i<5;i++) Assert.True((await a.AccessFailedAsync(one)).Succeeded);
        Assert.True(await a.IsLockedOutAsync(one));
        await using var connection=SqlFoundation.Runtime().CreateConnection(); await connection.OpenAsync(); await SqlFoundation.Runtime().VerifyAsync(connection);
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM [identity].SecurityEvent"));
        await using var audit=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        Assert.True(await audit.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM [identity].SecurityEvent")>0);
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>connection.ExecuteAsync("UPDATE [identity].SecurityEvent SET Action='Revoked'"));
    }
    [Fact]
    public async Task LastAdminProtectionAndConcurrentDisableCannotRemoveAllAdministrators()
    {
        var first=await User("Administrator"); var second=await User("Administrator");
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var activeIds=(await admin.QueryAsync<string>("SELECT u.Id FROM [identity].AspNetUsers u JOIN [identity].AspNetUserRoles r ON r.UserId=u.Id WHERE u.IsActive=1 AND r.RoleId='Administrator' AND u.Id NOT IN @pair",new {pair=new[]{first.Id,second.Id}})).ToArray();
        // All accounts affected by this reversible probe are Mission 015-owned test accounts.
        await admin.ExecuteAsync("UPDATE [identity].AspNetUsers SET IsActive=0 WHERE Id IN @ids",new {ids=activeIds});
        try
        {
            async Task<bool> Disable(ApplicationUser actor,ApplicationUser target)
            {
                using var scope=fixture.Factory.Services.CreateScope();
                var principal=PolicyTests.Actor(actor.Id,"Administrator",true,actor.SecurityStamp);
                try { await scope.ServiceProvider.GetRequiredService<AccountService>().AdministerAsync(principal,target.Id,"disable",null); return true; }
                catch(AccountRefusedException) { return false; }
            }
            Assert.Equal(1,(await Task.WhenAll(Disable(first,second),Disable(second,first))).Count(p=>p));
            var survivor=await admin.QuerySingleAsync<string>("SELECT Id FROM [identity].AspNetUsers WHERE IsActive=1 AND Id IN @ids",new {ids=new[]{first.Id,second.Id}});
            using var scope=fixture.Factory.Services.CreateScope(); var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var current=(await users.FindByIdAsync(survivor))!;
            var principal=PolicyTests.Actor(survivor,"Administrator",true,current.SecurityStamp);
            await Assert.ThrowsAsync<AccountRefusedException>(()=>scope.ServiceProvider.GetRequiredService<AccountService>().AdministerAsync(principal,survivor,"disable",null));
        }
        finally { await admin.ExecuteAsync("UPDATE [identity].AspNetUsers SET IsActive=1 WHERE Id IN @ids",new {ids=activeIds}); }
    }
    [Fact]
    public async Task RolesAndRevocationInvalidateOldActorAndNoFinancialComposition()
    {
        var actor=await Administrator(); var user=await User(); var old=PolicyTests.Actor(user.Id,"Viewer",false,user.SecurityStamp);
        using(var scope=fixture.Factory.Services.CreateScope())
        {
            Assert.Null(scope.ServiceProvider.GetService<SqlCaptureStore>()); Assert.Null(scope.ServiceProvider.GetService<SqlStatementArtifactStore>());
            var context=scope.ServiceProvider.GetRequiredService<IdentityContext>(); Assert.All(context.Model.GetEntityTypes(),e=>Assert.Equal("identity",e.GetSchema()));
            await scope.ServiceProvider.GetRequiredService<AccountService>().AdministerAsync(actor,user.Id,"role","Accountant");
        }
        using(var scope=fixture.Factory.Services.CreateScope()) await Assert.ThrowsAsync<AccountRefusedException>(()=>scope.ServiceProvider.GetRequiredService<AccountService>().ChangeProfileAsync(old,"Forged"));
    }
}
