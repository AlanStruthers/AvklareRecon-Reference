using System.Data;
using Avklare.Recon.Application;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    [Fact]
    public Task ScopedCreationLeavesExpiredAndCompetingOperationsUntouched() => WithFundingRollback(async scope =>
    {
        var owner = await scope.CreateActorAsync();
        var other = await scope.CreateActorAsync();
        var expired = await SeedScopedAsync(scope, other, state: "Leased", expired: true);
        var competing = await SeedScopedAsync(scope, other);
        var wanted = await SeedScopedAsync(scope, owner);
        var before = await ReadScopedRowsAsync(scope, expired.Operation, competing.Operation);

        var claimed = Assert.IsType<ManagedJob>(await scope.Store.ClaimScopedAsync(owner, wanted.Operation, wanted.Wallet, null, false, default));
        Assert.Equal(wanted.Operation, claimed.OperationId);
        Assert.Equal(owner.UserId, claimed.OwnerId);
        Assert.Equal("Create", claimed.Kind);
        Assert.Equal(1, claimed.Fence);
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, wanted.Operation, wanted.Wallet, null, false, default));
        Assert.Equal(before, await ReadScopedRowsAsync(scope, expired.Operation, competing.Operation));
    });

    [Theory]
    [InlineData("owner")]
    [InlineData("wallet")]
    [InlineData("epoch")]
    [InlineData("operation")]
    [InlineData("offline intent")]
    public Task ScopedRecoveryRejectsMismatchedScopeBeforeAnyWrite(string mismatch) => WithFundingRollback(async scope =>
    {
        var owner = await scope.CreateActorAsync();
        var other = await scope.CreateActorAsync();
        var epoch = Guid.NewGuid();
        var wanted = await SeedScopedAsync(scope, owner, epoch, "Dispatch", expired: true, live: mismatch != "offline intent");
        var before = await ReadScopedRowsAsync(scope, wanted.Operation);
        Assert.Null(await scope.Store.ClaimScopedAsync(mismatch == "owner" ? other : owner,
            mismatch == "operation" ? Guid.NewGuid() : wanted.Operation, mismatch == "wallet" ? Guid.NewGuid() : wanted.Wallet,
            mismatch == "epoch" ? Guid.NewGuid() : epoch, true, default));
        Assert.Equal(before, await ReadScopedRowsAsync(scope, wanted.Operation));
    });

    [Fact]
    public Task ScopedClaimRechecksCurrentActorAuthorization() => WithFundingRollback(async scope =>
    {
        var owner = await scope.CreateActorAsync();
        var wanted = await SeedScopedAsync(scope, owner);
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            scope.Store.ClaimScopedAsync(owner with { SessionStamp = "revoked" }, wanted.Operation, wanted.Wallet, null, false, default));
        Assert.Equal(51802, error.Number);
    });

    [Theory]
    [InlineData("Queued")]
    [InlineData("Leased")]
    public Task ScopedObservationCannotLeaseOrExpireUndispatchedFunding(string state) => WithFundingRollback(async scope =>
    {
        var owner = await scope.CreateActorAsync();
        var epoch = Guid.NewGuid();
        var wanted = await SeedScopedAsync(scope, owner, epoch, state, expired: true);
        var before = await ReadScopedRowsAsync(scope, wanted.Operation);
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, wanted.Operation, wanted.Wallet, epoch, true, default));
        Assert.Equal(before, await ReadScopedRowsAsync(scope, wanted.Operation));
    });

    [Fact]
    public async Task ScopedConcurrentClaimsSerializeAndIssueOnlyOneFence()
    {
        await using var contender = await SqlFoundation.Migration(SqlFoundation.ManagedFundingDatabase).OpenMigrationAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await contender.ExecuteAsync("EXECUTE AS USER='Mission018ManagedRuntime'");
        Task<ManagedJob?>? pending = null;
        await WithFundingRollback(async scope =>
        {
            var owner = await scope.CreateActorAsync();
            var wanted = await SeedScopedAsync(scope, owner);
            var job = Assert.IsType<ManagedJob>(
                await scope.Store.ClaimScopedAsync(owner, wanted.Operation, wanted.Wallet, null, false, default));
            Assert.Equal(1, job.Fence);
            Assert.Equal(0, await contender.ExecuteScalarAsync<int>(
                "SELECT APPLOCK_TEST('public','AvklareIdentityAdministration','Exclusive','Session')"));
            pending = contender.QuerySingleOrDefaultAsync<ManagedJob>(new CommandDefinition("managed.ClaimScoped", new
            {
                OperationId = wanted.Operation, ActorId = owner.UserId, owner.SessionStamp, WalletId = wanted.Wallet
            }, commandType: CommandType.StoredProcedure, cancellationToken: deadline.Token));
            await Task.Delay(200, deadline.Token);
            Assert.False(pending.IsCompleted);
            Assert.Null(await scope.Store.ClaimScopedAsync(owner, wanted.Operation, wanted.Wallet, null, false, default));
        });
        // The second SQL session enters only after rollback removes the fixture owner.
        Assert.NotNull(pending);
        Assert.Equal(51802, (await Assert.ThrowsAsync<SqlException>(() => pending)).Number);
    }

    [Fact]
    public Task ScopedRecoveryUsesExpiredPermitWithoutSecondDispatchOrExtraPasses() => WithFundingRollback(async scope =>
    {
        var owner = await scope.CreateActorAsync();
        var other = await scope.CreateActorAsync();
        var create = await SeedScopedAsync(scope, owner);
        var creation = Assert.IsType<ManagedJob>(await scope.Store.ClaimScopedAsync(owner, create.Operation, create.Wallet, null, false, default));
        await CommitFixture(scope.Store, creation, NewAddress());

        const string generation = "scoped-claim-test";
        var epoch = await scope.ConfigureAsync(generation);
        var fund = Guid.NewGuid();
        await scope.Store.ReserveAsync(owner, "Fund", fund, create.Wallet, 1, null, epoch, default, live: true);
        var job = Assert.IsType<ManagedJob>(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, false, default));
        var permit = new { Epoch = epoch, Generation = generation, AnchorIndex = 80595L, AnchorHash = FundingHead, NetworkEvidence = "{}" };
        await scope.Store.WorkAsync(job, "Permit", permit, default, live: true);
        Assert.Equal(15, await scope.AdminAsync((c, tx) => c.ExecuteScalarAsync<int>(
            "SELECT DATEDIFF(second,DispatchedUtc,LeaseUtc) FROM managed.Operation WHERE OperationId=@fund", new { fund }, tx)));
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, true, default));

        var sibling = await SeedScopedAsync(scope, other, Guid.NewGuid(), "Dispatch", expired: true);
        var before = await ReadScopedRowsAsync(scope, sibling.Operation);
        await ExpireAsync(scope, fund);
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, false, default));
        var observed = Assert.IsType<ManagedJob>(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, true, default));
        Assert.Equal("Observe", observed.Kind);
        Assert.Null(observed.AcknowledgedHash);
        Assert.Equal(job.Fence + 1, observed.Fence);
        Assert.Equal("Unknown", (await scope.Store.ReadAsync(owner, create.Wallet, default)).Single(r => r.OperationId == fund).Receipt);
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, true, default));

        await ExpireAsync(scope, fund);
        var second = Assert.IsType<ManagedJob>(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, true, default));
        Assert.Equal(observed.Fence + 1, second.Fence);
        await ExpireAsync(scope, fund);
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, true, default));
        Assert.Null(await scope.Store.ClaimScopedAsync(owner, fund, create.Wallet, epoch, false, default));
        Assert.Equal("Unresolved", (await scope.Store.ReadAsync(owner, create.Wallet, default)).Single(r => r.OperationId == fund).State);
        Assert.Equal(before, await ReadScopedRowsAsync(scope, sibling.Operation));
        var error = await Assert.ThrowsAsync<SqlException>(() => scope.Store.WorkAsync(job, "Permit", permit, default, live: true));
        Assert.Equal(52002, error.Number);
    });

    private static async Task<(Guid Operation, Guid Wallet)> SeedScopedAsync(FundingFixture scope, PortfolioActor owner,
        Guid? epoch = null, string state = "Queued", bool expired = false, bool live = true)
    {
        var operation = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        // These synthetic queue rows exist only in the rollback fixture. No wallet is generated.
        await scope.AdminAsync((c, tx) => c.ExecuteAsync("""
            DECLARE @now datetime2(7)=SYSUTCDATETIME(),@kind varchar(8)=CASE WHEN @epoch IS NULL THEN 'Create' ELSE 'Fund' END;
            INSERT managed.Operation(OperationId,WalletId,OwnerId,Stamp,Kind,RequestHash,Label,Version,Address,Generation,
                Epoch,AmountDrops,CreatedUtc,State,LeaseUtc,DispatchedUtc,AnchorIndex,AnchorHash)
            VALUES(@operation,@wallet,@UserId,@SessionStamp,@kind,HASHBYTES('SHA2_256',CONVERT(binary(16),@operation)),
                CASE WHEN @epoch IS NULL THEN 'Scoped claim fixture' END,
                CASE WHEN @epoch IS NOT NULL THEN 1 END,CASE WHEN @epoch IS NOT NULL THEN @address END,
                CASE WHEN @epoch IS NOT NULL THEN 'scoped-claim-test' END,@epoch,CASE WHEN @epoch IS NOT NULL THEN 100 END,
                CASE WHEN @expired=1 THEN DATEADD(minute,-11,@now) ELSE @now END,@state,
                CASE WHEN @state<>'Queued' THEN DATEADD(second,CASE WHEN @expired=1 THEN -1 ELSE 130 END,@now) END,
                CASE WHEN @state='Dispatch' THEN DATEADD(day,-1,@now) END,
                CASE WHEN @state='Dispatch' THEN 80595 END,CASE WHEN @state='Dispatch' THEN @head END);
            IF @epoch IS NOT NULL AND @live=1 INSERT managed.LiveIntent VALUES(@operation);
            """, new { operation, wallet, owner.UserId, owner.SessionStamp, epoch, state, expired, live, address = Address, head = FundingHead }, tx));
        return (operation, wallet);
    }

    private static Task<int> ExpireAsync(FundingFixture scope, Guid operation) => scope.AdminAsync((c, tx) => c.ExecuteAsync(
        "UPDATE managed.Operation SET LeaseUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE OperationId=@operation",
        new { operation }, tx));

    private static Task<string> ReadScopedRowsAsync(FundingFixture scope, params Guid[] operations) =>
        scope.AdminAsync((c, tx) => c.QuerySingleAsync<string>("""
            SELECT (SELECT q.*,r.Outcome,r.TransactionHash,r.RecordedUtc
                FROM managed.Operation q LEFT JOIN managed.Receipt r ON r.OperationId=q.OperationId
                WHERE q.OperationId IN @operations ORDER BY q.OperationId FOR JSON PATH,INCLUDE_NULL_VALUES);
            """, new { operations }, tx));
}
