using System.Data;
using System.Text.Json;
using Avklare.Recon.Application;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    private static string Declaration(string currency="XRP",string? issuer=null,string quantity="0") =>
        JsonSerializer.Serialize(new[]{new OpeningDeclaration(currency,issuer,quantity)});

    public static IEnumerable<object[]> InvalidDeclarationShapes()
    {
        var invalid=new Dictionary<string,string>
        {
            ["missing-all"]="[{}]",
            ["missing-currency"]="[{\"Issuer\":null,\"Quantity\":\"0\"}]",
            ["missing-issuer"]="[{\"Currency\":\"XRP\",\"Quantity\":\"0\"}]",
            ["missing-quantity"]="[{\"Currency\":\"XRP\",\"Issuer\":null}]",
            ["null-currency"]="[{\"Currency\":null,\"Issuer\":null,\"Quantity\":\"0\"}]",
            ["null-quantity"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":null}]",
            ["duplicate-currency"]="[{\"Currency\":\"XRP\",\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":\"0\"}]",
            ["duplicate-issuer"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Issuer\":null,\"Quantity\":\"0\"}]",
            ["duplicate-quantity"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":\"0\",\"Quantity\":\"1\"}]",
            ["escaped-duplicate-key"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Issu\\u0065r\":null,\"Quantity\":\"0\"}]",
            ["unknown-key"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":\"0\",\"Verified\":true}]",
            ["wrong-key-case"]="[{\"Currency\":\"XRP\",\"issuer\":null,\"Quantity\":\"0\"}]",
            ["trailing-key-space"]="[{\"Currency\":\"XRP\",\"Issuer \":null,\"Quantity\":\"0\"}]",
            ["key-null-character"]="[{\"Currency\":\"XRP\",\"Issuer\\u0000\":null,\"Quantity\":\"0\"}]",
            ["top-object"]="{\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":\"0\"}",
            ["null-element"]="[null]",["array-element"]="[[]]",["number-element"]="[0]",["string-element"]="[\"XRP\"]",["boolean-element"]="[true]",
            ["incomplete-second-asset"]="[{\"Currency\":\"XRP\",\"Issuer\":null,\"Quantity\":\"0\"},{}]",
            ["native-issuer-string"]=Declaration(issuer:Issuer),["issued-issuer-null"]=Declaration("USD"),
            ["currency-alias"]=Declaration("XRP "),["unicode-currency"]=Declaration("\uFF38RP"),
            ["unicode-issuer"]=Declaration("USD","\uFF52"+Issuer[1..]),
            ["hex-currency-alias"]=Declaration("0000000000000000000000005553440000000000",Issuer),
            ["duplicate-assets"]="["+Declaration()[1..^1]+","+Declaration()[1..^1]+"]"
        };
        foreach(var property in new[]{"Currency","Issuer","Quantity"})
            foreach(var type in new[]{"0","true","false","[]","{}"})
                invalid[property+"-type-"+type]="[{\"Currency\":"+(property=="Currency"?type:"\"XRP\"")+",\"Issuer\":"+(property=="Issuer"?type:"null")+",\"Quantity\":"+(property=="Quantity"?type:"\"0\"")+"}]";
        foreach(var quantity in new[]{"","+0","-0","00","01","0.0","1.0","1e2",".5","1..2","1-2","--1","1."," 1","1 ","1\t","1\n","1\0","\uFF11","\u0661","\u00B9","\u22121","1\u00A0","1\u200B",new string('1',129)})
            invalid["quantity-"+JsonSerializer.Serialize(quantity)]=Declaration(quantity:quantity);
        invalid["issued-overprecision"]=Declaration("USD",Issuer,"0."+new string('1',129));
        invalid["issued-negative-zero"]=Declaration("USD",Issuer,"-0");
        foreach(var item in invalid) yield return [item.Key,item.Value];
    }

    private static Task<string> RawMutation(SqlConnection connection,PortfolioActor actor,WalletCommand command,string balances) =>
        connection.QuerySingleAsync<string>("portfolio.Mutate",new{ActorId=actor.UserId,actor.SessionStamp,command.OperationId,command.Action,
            command.WalletId,command.ExpectedVersion,command.Address,command.Label,command.OpeningDate,Balances=balances},commandType:CommandType.StoredProcedure);

    private static Task<string> OwnerSnapshot(SqlConnection connection,PortfolioActor actor)=>connection.QuerySingleAsync<string>("""
        SELECT (SELECT * FROM portfolio.Wallet WHERE OwnerId=@id ORDER BY WalletId FOR JSON PATH,INCLUDE_NULL_VALUES) Wallets,
         (SELECT r.* FROM portfolio.Revision r JOIN portfolio.Wallet w ON w.WalletId=r.WalletId WHERE w.OwnerId=@id ORDER BY r.WalletId,r.Version FOR JSON PATH,INCLUDE_NULL_VALUES) Revisions,
         (SELECT * FROM portfolio.Receipt WHERE OwnerId=@id ORDER BY OperationId FOR JSON PATH,INCLUDE_NULL_VALUES) Receipts
        FOR JSON PATH,WITHOUT_ARRAY_WRAPPER
        """,new{id=actor.UserId});

    [Theory]
    [MemberData(nameof(InvalidDeclarationShapes))]
    public async Task CompleteAssetShapeRejectsBeforeAnyMutationAndAllowsSafeRetry(string name,string json)
    {
        var actor=await Actor();var command=Register();await Store().ExecuteAsync(actor,command);
        await using var runtime=await Runtime().OpenAsync();
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var before=await OwnerSnapshot(admin,actor);
        foreach(var rejected in new[]{Register(NewAddress()),command with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1}})
        {
            var error=await Assert.ThrowsAsync<SqlException>(()=>RawMutation(runtime,actor,rejected,json));
            Assert.True(error.Number==51803,$"{name}: expected declaration rejection, received SQL error {error.Number}.");
            Assert.Equal(before,await OwnerSnapshot(admin,actor));
        }
        // Reuse a failed operation ID with a valid complete declaration: no failure receipt was inserted.
        var retry=command with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1};
        await Assert.ThrowsAsync<SqlException>(()=>RawMutation(runtime,actor,retry,json));
        var saved=JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,retry,Declaration()))!;
        Assert.Equal(2,saved.Version);Assert.Equal(Declaration(),saved.Balances);
    }

    [Theory]
    [InlineData("0")][InlineData("1")][InlineData("-1")][InlineData("0.1")][InlineData("-0.0000000000000000000000000001")]
    public async Task CompleteIssuedAssetShapeRetainsExactCanonicalQuantity(string quantity)
    {
        var actor=await Actor();await using var runtime=await Runtime().OpenAsync();
        var json=Declaration("USD",Issuer,quantity);
        var saved=JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,Register(),json))!;
        Assert.Equal(json,saved.Balances);
    }

    [Fact]
    public async Task CompleteShapePreservesUnknownZeroAndPropertyOrder()
    {
        var actor=await Actor();var command=Register();await using var runtime=await Runtime().OpenAsync();
        Assert.Equal("[]",JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,command,"[]"))!.Balances);
        const string explicitZero="[{\"Quantity\":\"0\",\"Issuer\":null,\"Currency\":\"XRP\"}]";
        var revision=command with{OperationId=Guid.NewGuid(),Action="Revise",ExpectedVersion=1};
        Assert.Equal(explicitZero,JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,revision,explicitZero))!.Balances);
        var history=await Store().RevisionsAsync(actor,command.WalletId);
        Assert.Equal("[]",history[0].Balances);Assert.Equal(explicitZero,history[1].Balances);
    }

    [Fact]
    public async Task CompleteShapeAcceptsExactQuantityPrecisionBoundaries()
    {
        var actor=await Actor();await using var runtime=await Runtime().OpenAsync();
        var json=JsonSerializer.Serialize(new[]{new OpeningDeclaration("XRP",null,new string('9',128)),
            new OpeningDeclaration("USD",Issuer,"-"+new string('9',128)+"."+new string('1',128))});
        Assert.Equal(json,JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,Register(),json))!.Balances);
    }

    [Theory]
    [InlineData("AvklareRecon_IdentityTest")][InlineData("AvklareRecon_DeploymentTest")]
    public async Task CompleteShapeRejectsNonAsciiQuantitiesOnBothGuardedDatabaseCollations(string database)
    {
        await using var admin=await SqlFoundation.Migration(database).OpenMigrationAsync();
        var actor=new PortfolioActor(Guid.NewGuid().ToString(),Guid.NewGuid().ToString());
        // Private test-only identities have no password and cannot sign in. No existing account changes.
        await admin.ExecuteAsync("""
            INSERT [identity].AspNetUsers(Id,IsActive,DisplayName,UserName,NormalizedUserName,SecurityStamp,
                EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount)
            VALUES(@id,1,N'Mission 016 JSON validation',@login,@normalized,@stamp,0,0,0,0,0);
            INSERT [identity].AspNetUserRoles(UserId,RoleId) VALUES(@id,N'Accountant');
            """,new{id=actor.UserId,login="mission016-shape-"+actor.UserId,normalized=("mission016-shape-"+actor.UserId).ToUpperInvariant(),stamp=actor.SessionStamp});
        Assert.False(string.IsNullOrEmpty(await admin.ExecuteScalarAsync<string>("SELECT CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation'))")));
        await using var runtime=await Runtime(database).OpenAsync();
        var command=Register();
        foreach(var quantity in new[]{"\uFF10","\uFF11","\u0660","\u0661","\u00B9","\u22121","1\u00A0","1\u200B","1\0"})
            Assert.Equal(51803,(await Assert.ThrowsAsync<SqlException>(()=>RawMutation(runtime,actor,command,Declaration(quantity:quantity)))).Number);
        Assert.Equal("[]",JsonSerializer.Deserialize<PortfolioWallet>(await RawMutation(runtime,actor,command,"[]"))!.Balances);
    }
}
