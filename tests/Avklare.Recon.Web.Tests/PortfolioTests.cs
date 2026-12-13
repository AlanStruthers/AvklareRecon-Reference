using System.Data;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Identity;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[Collection("web")]
public sealed partial class PortfolioTests(WebFixture fixture)
{
    public static PortfolioDatabase Runtime(string? name=null)
    {
        name ??= SqlFoundation.WebDatabase;
        return new(SqlFoundation.TestConnection(name),
            new("ALGIEBA","ALGIEBA",name,"Mission016PortfolioRuntime",SqlFoundation.Manifest.ReleaseHash(SqlFoundation.ReleaseVersion(name)),true),
            async(c,t)=>await c.ExecuteAsync(new CommandDefinition("EXECUTE AS USER='Mission016PortfolioRuntime'",cancellationToken:t)));
    }
    public const string Address="rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh";
    public const string Issuer="rPT1Sjq2YGrBMTttX4GZHjKu9dyfzbpAYe";
    private async Task<PortfolioActor> Actor(string role="Accountant")
    {
        using var scope=fixture.Factory.Services.CreateScope();
        var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user=new ApplicationUser{UserName="mission016-"+Guid.NewGuid().ToString("N"),DisplayName="Portfolio validation",IsActive=true};
        Assert.True((await users.CreateAsync(user,WebFixture.Password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user,role)).Succeeded);
        return new(user.Id,user.SecurityStamp!);
    }
    private static WalletCommand Register(string address=Address)=>new(Guid.NewGuid(),"Register",Guid.NewGuid(),0,address,"Test wallet",DateTime.UtcNow.Date,[]);
    private static SqlWalletPortfolio Store()=>new(Runtime());
    private static string NewAddress()
    {
        const string alphabet="rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz";
        var body=new byte[21];System.Security.Cryptography.RandomNumberGenerator.Fill(body.AsSpan(1));
        var bytes=body.Concat(System.Security.Cryptography.SHA256.HashData(System.Security.Cryptography.SHA256.HashData(body)).Take(4)).ToArray();
        var value=new System.Numerics.BigInteger(bytes,isUnsigned:true,isBigEndian:true);var text="";
        while(value>0){value=System.Numerics.BigInteger.DivRem(value,58,out var digit);text=alphabet[(int)digit]+text;}
        return new string('r',bytes.TakeWhile(b=>b==0).Count())+text;
    }
    [Fact]
    public async Task ConcurrentQuotaReactivationAndPolicyReductionRetainHistory()
    {
        var a=await Actor();var s=Store();var commands=Enumerable.Range(0,4).Select(_=>Register(NewAddress())).ToArray();
        async Task<bool> Attempt(WalletCommand c){try{await s.ExecuteAsync(a,c);return true;}catch(SqlException e) when(e.Number==51807){return false;}}
        Assert.Equal(3,(await Task.WhenAll(commands.Select(Attempt))).Count(x=>x));
        var wallets=await s.ReadAsync(a);Assert.Equal(3,wallets.Count);
        var first=wallets[0];var retired=await s.ExecuteAsync(a,new(Guid.NewGuid(),"Retire",first.WalletId,first.Version,first.Address,first.Label,first.OpeningDate,[]));
        Assert.True(await Attempt(commands.Single(c=>wallets.All(w=>w.WalletId!=c.WalletId))));
        await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,new(Guid.NewGuid(),"Reactivate",first.WalletId,retired.Version,first.Address,first.Label,first.OpeningDate,[])));
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var prior=await admin.ExecuteScalarAsync<int>("SELECT WalletLimit FROM portfolio.Policy WHERE PolicyId=1");
        await admin.ExecuteAsync("UPDATE portfolio.Policy SET WalletLimit=1 WHERE PolicyId=1");
        try{Assert.Equal(4,(await s.ReadAsync(a)).Count);await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,Register(NewAddress())));}
        finally{await admin.ExecuteAsync("UPDATE portfolio.Policy SET WalletLimit=@prior WHERE PolicyId=1",new{prior});}
    }
    [Theory]
    [InlineData("DailyCreationLimit")][InlineData("DailyRevisionLimit")][InlineData("RetainedWalletLimit")][InlineData("RetainedOperationLimit")]
    public async Task SqlAuthoritativeRetentionAndRateLimitsCannotBeBypassed(string column)
    {
        var a=await Actor();var s=Store();var command=Register(NewAddress());await s.ExecuteAsync(a,command);
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        // Column is a fixed theory value, never request input.
        var prior=await admin.ExecuteScalarAsync<int>($"SELECT [{column}] FROM portfolio.Policy WHERE PolicyId=1");
        await admin.ExecuteAsync($"UPDATE portfolio.Policy SET [{column}]=1 WHERE PolicyId=1");
        try
        {
            Assert.Equal(command.WalletId,(await s.ExecuteAsync(a,command)).WalletId);
            await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,Register(NewAddress())));
            Assert.Single(await s.ReadAsync(a));
        }
        finally{await admin.ExecuteAsync($"UPDATE portfolio.Policy SET [{column}]=@prior WHERE PolicyId=1",new{prior});}
    }
    [Fact]
    public async Task PortfolioWaitsForIdentityRevocationLockAndRejectsOriginalStamp()
    {
        var a=await Actor();
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await using var tx=(SqlTransaction)await admin.BeginTransactionAsync();
        await admin.ExecuteAsync("[identity].LockAdministration",transaction:tx,commandType:CommandType.StoredProcedure);
        var mutation=Store().ExecuteAsync(a,Register());
        await Task.Delay(200);Assert.False(mutation.IsCompleted);
        await admin.ExecuteAsync("UPDATE [identity].AspNetUsers SET IsActive=0,SecurityStamp=@stamp WHERE Id=@id",new{stamp=Guid.NewGuid().ToString(),id=a.UserId},tx);
        await tx.CommitAsync();
        Assert.Equal(51802,(await Assert.ThrowsAsync<SqlException>(()=>mutation)).Number);
    }
    [Theory]
    [InlineData("GRANT SELECT ON portfolio.Wallet TO AvklarePortfolioRuntime","REVOKE SELECT ON portfolio.Wallet FROM AvklarePortfolioRuntime")]
    [InlineData("GRANT EXECUTE ON portfolio.Authorize TO AvklarePortfolioRuntime","REVOKE EXECUTE ON portfolio.Authorize FROM AvklarePortfolioRuntime")]
    [InlineData("ALTER ROLE db_datareader ADD MEMBER Mission016PortfolioRuntime","ALTER ROLE db_datareader DROP MEMBER Mission016PortfolioRuntime")]
    [InlineData("GRANT CREATE TABLE TO Mission016PortfolioRuntime","REVOKE CREATE TABLE FROM Mission016PortfolioRuntime")]
    [InlineData("CREATE INDEX Mission016Unexpected ON portfolio.Wallet(Label)","DROP INDEX Mission016Unexpected ON portfolio.Wallet")]
    public async Task PortfolioPrivilegeAndCatalogDriftFailClosed(string arrange,string restore)
    {
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync(arrange);
        try{await Assert.ThrowsAsync<InvalidOperationException>(()=>Runtime().OpenAsync());}
        finally{await admin.ExecuteAsync(restore);}
    }
    [Fact]
    public async Task UnknownZeroRevisionsLostAcknowledgementAndRetirementPreserveIdentity()
    {
        var a=await Actor();var store=Store();var cmd=Register();
        var w=await store.ExecuteAsync(a,cmd);
        Assert.Equal("[]",w.Balances);Assert.Equal("Pending",w.State);Assert.Equal("Unestablished",w.BoundaryStatus);
        Assert.Equal(w,await store.ExecuteAsync(a,cmd));
        await Assert.ThrowsAsync<SqlException>(()=>store.ExecuteAsync(a,cmd with{Label="conflict"}));
        var revise=cmd with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1,Balances=[new("XRP",null,"0"),new("USD",Issuer,"-1.0000000000000000000000000001")]};
        var v2=await store.ExecuteAsync(a,revise);Assert.Equal(2,v2.Version);
        await Assert.ThrowsAsync<SqlException>(()=>store.ExecuteAsync(a,revise with{OperationId=Guid.NewGuid()}));
        Assert.Equal(w,await store.ExecuteAsync(a,cmd)); // replay returns original result even after later revisions
        var retire=revise with{OperationId=Guid.NewGuid(),Action="Retire",ExpectedVersion=2};
        var retired=await store.ExecuteAsync(a,retire);Assert.Equal("Retired",retired.State);
        var active=await store.ExecuteAsync(a,retire with{OperationId=Guid.NewGuid(),Action="Reactivate",ExpectedVersion=3});
        Assert.Equal(w.WalletId,active.WalletId);Assert.Equal("Pending",active.State);
        var history=await store.RevisionsAsync(a,w.WalletId);Assert.Equal(4,history.Count);Assert.Equal("[]",history[0].Balances);
    }
    [Fact]
    public async Task ForeignUnknownAdminViewerSamplesAndDirectSqlAreIsolated()
    {
        var a=await Actor();var b=await Actor("Administrator");var viewer=await Actor("Viewer");var s=Store();var command=Register();var w=await s.ExecuteAsync(a,command);
        Assert.Empty(await s.ReadAsync(b,w.WalletId));Assert.Empty(await s.ReadAsync(b,Guid.NewGuid()));Assert.Empty(await s.RevisionsAsync(b,w.WalletId));
        var foreign=command with{OperationId=Guid.NewGuid(),Action="Retire",ExpectedVersion=1};
        var e1=await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(b,foreign));
        var e2=await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(b,foreign with{WalletId=Guid.NewGuid()}));Assert.Equal(e1.Number,e2.Number);
        await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(viewer,Register()));Assert.Empty(await s.ReadAsync(viewer));
        var samples=await s.SamplesAsync(viewer);Assert.Single(samples);
        await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,foreign with{WalletId=samples[0].SampleId}));
        Assert.Single(await s.ReadAsync(a));Assert.Empty(await s.ReadAsync(b));
    }
    [Fact]
    public async Task SameAddressAcrossOwnersAndConcurrentDuplicatesAreAtomic()
    {
        var a=await Actor();var b=await Actor();var s=Store();
        async Task<bool> Attempt(PortfolioActor actor){try{await s.ExecuteAsync(actor,Register());return true;}catch(SqlException){return false;}}
        Assert.Equal(1,(await Task.WhenAll(Attempt(a),Attempt(a))).Count(x=>x));
        Assert.True(await Attempt(b));Assert.Single(await s.ReadAsync(a));Assert.Single(await s.ReadAsync(b));
    }
    [Fact]
    public async Task RuntimeCannotAccessFinancialIdentityDmlDdlOrInternalProcedures()
    {
        foreach(var database in new[]{"AvklareRecon_IdentityTest","AvklareRecon_DeploymentTest"})
        {
            await using var c=await Runtime(database).OpenAsync();
            foreach(var sql in new[]{"SELECT * FROM portfolio.Wallet","UPDATE portfolio.Policy SET WalletLimit=1000","DELETE FROM portfolio.Revision","SELECT * FROM [identity].AspNetUsers","UPDATE [identity].AspNetUsers SET IsActive=1","SELECT * FROM capture.Network","SELECT * FROM statement.Snapshot","SELECT * FROM dbo.AvklareDeploymentJournal","CREATE TABLE portfolio.Forbidden(Id int)","ALTER ROLE db_owner ADD MEMBER Mission016PortfolioRuntime","EXEC portfolio.Authorize N'x',N'x',0"})
                await Assert.ThrowsAsync<SqlException>(()=>c.ExecuteAsync(sql));
        }
    }
    [Fact]
    public async Task SqlRejectsBadDatesAssetsAddressesAndDoesNotConsumeReceipts()
    {
        var a=await Actor();var s=Store();var c=Register();
        foreach(var bad in new[]{c with{Address=Address[..^1]+"p"},c with{Address="X"+Address},c with{OpeningDate=DateTime.UtcNow.Date.AddDays(1)},c with{OpeningDate=DateTime.UtcNow.Date.AddDays(-8)},c with{OpeningDate=DateTime.UtcNow.Date.AddHours(1)},
            c with{Balances=[new("XRP",null,"-1")]},c with{Balances=[new("XRP",null,"0.1")]},c with{Balances=[new("XRP",null,"00")]},c with{Balances=[new("USD",null,"1")]},c with{Balances=[new("usd",Issuer,"1")]},c with{Balances=[new("USD",Issuer,"-0")]},c with{Balances=[new("USD",Issuer,"1.0")]},c with{Balances=[new("USD",Issuer,"1e2")]},c with{Balances=[new("XRP",null,"0"),new("XRP",null,"1")]}})
            await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,bad));
        Assert.Empty(await s.ReadAsync(a));
        var accepted=await s.ExecuteAsync(a,c with{OpeningDate=DateTime.UtcNow.Date.AddDays(-7)});Assert.Equal(1,accepted.Version);
    }
    [Theory]
    [InlineData("XRP ",null)]
    [InlineData("USD","Ã¯Â½â€™PT1Sjq2YGrBMTttX4GZHjKu9dyfzbpAYe")]
    public async Task SqlRejectsAssetIdentityAliases(string currency,string? issuer)
    {
        var a=await Actor();
        await Assert.ThrowsAsync<SqlException>(()=>Store().ExecuteAsync(a,Register() with{Balances=[new(currency,issuer,"0")]}));
    }
    [Fact]
    public async Task ReceiptFailureRollsBackWalletRevisionAndCapacityThenSameOperationCanRetry()
    {
        var a=await Actor();var command=Register();
        await using var runtime=await Runtime().OpenAsync();
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync("CREATE TRIGGER portfolio.Mission016ReceiptFailure ON portfolio.Receipt AFTER INSERT AS THROW 51890,'Injected portfolio receipt failure.',1;");
        try
        {
            var error=await Assert.ThrowsAsync<SqlException>(()=>runtime.ExecuteAsync("portfolio.Mutate",new{ActorId=a.UserId,a.SessionStamp,command.OperationId,command.Action,command.WalletId,command.ExpectedVersion,command.Address,command.Label,command.OpeningDate,Balances="[]"},commandType:CommandType.StoredProcedure));
            Assert.Equal(51890,error.Number);
            Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@id)+(SELECT COUNT(*) FROM portfolio.Revision WHERE ActorId=@id)+(SELECT COUNT(*) FROM portfolio.Receipt WHERE OwnerId=@id)",new{id=a.UserId}));
        }
        finally{await admin.ExecuteAsync("DROP TRIGGER portfolio.Mission016ReceiptFailure");}
        Assert.Equal(1,(await Store().ExecuteAsync(a,command)).Version);
    }
    [Fact]
    public async Task SelfHostedOldDateRemainsUsableAfterHostedPolicyReturns()
    {
        var a=await Actor();var s=Store();var cmd=Register() with{OpeningDate=DateTime.UtcNow.Date.AddDays(-100)};
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var prior=await admin.ExecuteScalarAsync<string>("SELECT Mode FROM portfolio.Policy WHERE PolicyId=1");
        await admin.ExecuteAsync("UPDATE portfolio.Policy SET Mode='SelfHosted' WHERE PolicyId=1");
        try{await s.ExecuteAsync(a,cmd);}
        finally{await admin.ExecuteAsync("UPDATE portfolio.Policy SET Mode=@prior WHERE PolicyId=1",new{prior});}
        var revised=await s.ExecuteAsync(a,cmd with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1,Label="Existing history retained"});
        Assert.Equal(cmd.OpeningDate,revised.OpeningDate);
        await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,cmd with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=2,OpeningDate=cmd.OpeningDate.AddDays(1)}));
    }
    [Fact]
    public async Task ConcurrentRevisionAndRevokedSessionFailClosed()
    {
        var a=await Actor();var s=Store();var c=Register();await s.ExecuteAsync(a,c);
        async Task<bool> Revise(){try{await s.ExecuteAsync(a,c with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1});return true;}catch(SqlException){return false;}}
        Assert.Equal(1,(await Task.WhenAll(Revise(),Revise())).Count(x=>x));
        using(var scope=fixture.Factory.Services.CreateScope())
        {
            var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();var user=(await users.FindByIdAsync(a.UserId))!;
            Assert.True((await users.UpdateSecurityStampAsync(user)).Succeeded);
        }
        await Assert.ThrowsAsync<SqlException>(()=>s.ReadAsync(a));await Assert.ThrowsAsync<SqlException>(()=>s.ExecuteAsync(a,c));
    }
    [Theory]
    [InlineData("1e2","100")][InlineData("-0","0")][InlineData("1.2300","1.23")]
    public void AdapterCanonicalizesExactly(string input,string expected)=>Assert.Equal(expected,XrplPortfolioDeclarations.Canonicalize(new("USD",Issuer,input)).Quantity);
}
