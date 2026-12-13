using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Portfolio;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    private static async Task WithFundingRollback(Func<FundingFixture, Task> exercise)
    {
        var database = SqlFoundation.ManagedFundingDatabase;
        await using var connection = await SqlFoundation.Migration(database).OpenMigrationAsync();
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync();
        var fixture = new FundingFixture(connection, tx, database);
        await fixture.UseRuntimeAsync();
        try { await exercise(fixture); }
        finally
        {
            // The production procedures roll back the outer transaction on a rejected call.
            if (tx.Connection is not null) await tx.RollbackAsync();
        }
    }

    private sealed class FundingFixture(SqlConnection connection, SqlTransaction tx, string database)
    {
        public ManagedWalletDatabase Store { get; } = new(SqlFoundation.TestConnection(database),
            new("ALGIEBA", "ALGIEBA", database, ManagedPrincipal, SqlFoundation.Manifest.ReleaseHash(SqlFoundation.ReleaseVersion(database)), true),
            testPrincipal: null, validationTransaction: tx);

        public Task UseRuntimeAsync() => connection.ExecuteAsync("EXECUTE AS USER='Mission018ManagedRuntime'", transaction: tx);

        public async Task<T> AdminAsync<T>(Func<SqlConnection, SqlTransaction, Task<T>> action)
        {
            await connection.ExecuteAsync("REVERT", transaction: tx);
            try { return await action(connection, tx); }
            finally { if (tx.Connection is not null) await UseRuntimeAsync(); }
        }

        public async Task<PortfolioActor> CreateActorAsync()
        {
            var actor = new PortfolioActor(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            Assert.Equal(1, await AdminAsync((c, t) => c.ExecuteAsync("""
                SET NOCOUNT ON;
                INSERT [identity].AspNetUsers(Id,IsActive,DisplayName,SecurityStamp,
                    EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount)
                VALUES(@UserId,1,N'Managed funding rollback fixture',@SessionStamp,0,0,0,0,0);
                SET NOCOUNT OFF;
                INSERT [identity].AspNetUserRoles(UserId,RoleId)
                SELECT @UserId,Id FROM [identity].AspNetRoles WHERE NormalizedName=N'ACCOUNTANT';
                """, actor, t)));
            return actor;
        }

        public async Task<(PortfolioActor Owner, Guid Wallet, string Address)> CreateWalletAsync()
        {
            var actor = await CreateActorAsync();
            var operation = Guid.NewGuid();
            var wallet = Guid.NewGuid();
            var address = NewAddress();
            await Store.ReserveAsync(actor, "Create", operation, wallet, null, "Managed funding rollback fixture", null, default);
            await CommitFixture(Store, await Claim(Store, operation), address);
            return (actor, wallet, address);
        }

        public async Task<Guid> ConfigureAsync(string generation)
        {
            var epoch = Guid.NewGuid();
            await AdminAsync((c, t) => c.ExecuteAsync("EXEC managed.ConfigureFunding @generation,@epoch,100", new { generation, epoch }, t));
            return epoch;
        }

        public Task<string> ChangeWalletAsync(PortfolioActor owner, Guid wallet, string address, string action, long version) =>
            AdminAsync((c, tx) => c.QuerySingleAsync<string>("""
                EXEC portfolio.Mutate @ActorId,@SessionStamp,@OperationId,@Action,@WalletId,@ExpectedVersion,@Address,
                    N'Managed funding rollback fixture',@opening,N'[]'
                """, new
                {
                    ActorId = owner.UserId, owner.SessionStamp, OperationId = Guid.NewGuid(), Action = action,
                    WalletId = wallet, ExpectedVersion = version, Address = address, opening = DateTime.UtcNow.Date
                }, tx));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManagedFundingRequiresManagedWalletAndOwner(bool otherOwner) => WithFundingRollback(async scenario =>
    {
        var (owner, wallet, _) = await scenario.CreateWalletAsync();
        var actor = owner;
        if (otherOwner)
            actor = await scenario.CreateActorAsync();
        else
        {
            wallet = Guid.NewGuid();
            await scenario.ChangeWalletAsync(owner, wallet, NewAddress(), "Register", 0);
        }
        var epoch = await scenario.ConfigureAsync("mission018-owner-fixture");
        Assert.Equal(52001, (await Assert.ThrowsAsync<SqlException>(() =>
            scenario.Store.ReserveAsync(actor, "Fund", Guid.NewGuid(), wallet, 1, null, epoch, default))).Number);
    });

    [Fact]
    public Task OfflineFundingMatchesAcknowledgementAndCredit() => WithFundingRollback(async scenario =>
    {
        var (owner, wallet, address) = await scenario.CreateWalletAsync();
        var store = scenario.Store;
        const string generation = "mission018-browser-fixture";
        var epoch = await scenario.ConfigureAsync(generation);
        var operation = Guid.NewGuid();
        await store.ReserveAsync(owner, "Fund", operation, wallet, 1, null, epoch, default);
        var offline = new OfflineManagedFunding(new(OfflineManagedFunding.FaucetEndpoint, XrplTestnetTransport.RippleEndpoint,
            generation, 1, address, "100", "Acknowledged", FundingHash, 4, 1,
            [new(100, FundingHead, null, true), new(101, FundingLedger, FundingHead, true)],
            [new(FundingHash, 101, FundingLedger, true, "Payment", "tesSUCCESS", address, Address, "100", "12")]));
        var worker = new ManagedWalletWorker(store, null!, null!, new(true, epoch, generation), offline, offline,
            NullLogger<ManagedWalletWorker>.Instance);
        await worker.RunAsync(await Claim(store, operation, epoch), default);
        Assert.Equal("Acknowledged", (await store.ReadAsync(owner, wallet, default)).Single(x => x.OperationId == operation).Receipt);
        await worker.RunAsync(await Claim(store, operation, epoch), default);
        var result = (await store.ReadAsync(owner, wallet, default)).Single(x => x.OperationId == operation);
        Assert.Equal("Attributable", result.Observation);
        Assert.Equal("100", result.DeliveredDrops);
        Assert.Equal("12", result.FeeDrops);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("old receipt")]
    [InlineData("wrong address")]
    [InlineData("unmatched attribution")]
    public Task ManagedDispatchRecoveryPreservesAmbiguity(string? rejected) => WithFundingRollback(async scenario =>
    {
        var (owner, wallet, address) = await scenario.CreateWalletAsync();
        var store = scenario.Store;
        const string generation = "mission018-fixture";
        var epoch = await scenario.ConfigureAsync(generation);
        var fund = Guid.NewGuid();
        await store.ReserveAsync(owner, "Fund", fund, wallet, 1, null, epoch, default);
        var leased = await Claim(store, fund, epoch);
        await store.WorkAsync(leased, "Permit", new { Epoch = epoch, Generation = generation, AnchorIndex = 100L, AnchorHash = FundingHead }, default);
        await scenario.AdminAsync((c, tx) => c.ExecuteAsync(
            "UPDATE managed.Operation SET LeaseUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE OperationId=@fund", new { fund }, tx));
        var observation = await Claim(store, fund, epoch);
        Assert.Equal("Observe", observation.Kind);
        Assert.Equal("Unknown", (await store.ReadAsync(owner, wallet, default)).Single(x => x.OperationId == fund).Receipt);
        if (rejected == "old receipt")
        {
            Assert.Equal(52002, (await Assert.ThrowsAsync<SqlException>(
                () => store.WorkAsync(leased, "Receipt", new { Outcome = "Acknowledged" }, default))).Number);
            return;
        }

        var observed = new
        {
            Generation = generation, Outcome = "Observed", TransactionHash = FundingHash, LedgerHash = FundingLedger,
            LedgerIndex = 101L, Address = address, Sender = Address, DeliveredDrops = 99999999999999999L, FeeDrops = 12L
        };
        if (rejected is not null)
        {
            var invalid = rejected == "wrong address" ? observed with { Address = Address } : observed with { Outcome = "Attributable" };
            Assert.Equal(52002, (await Assert.ThrowsAsync<SqlException>(() => store.WorkAsync(observation, "Observe", invalid, default))).Number);
            return;
        }

        await scenario.ChangeWalletAsync(owner, wallet, address, "Retire", 1);
        await store.WorkAsync(observation, "Observe", observed, default);
        var row = (await store.ReadAsync(owner, wallet, default)).Single(x => x.OperationId == fund);
        Assert.Equal("Observed", row.Observation);
        Assert.Equal("99999999999999999", row.DeliveredDrops);
        Assert.Equal("12", row.FeeDrops);
        await scenario.AdminAsync((c, tx) => c.ExecuteAsync("EXEC managed.ConfigureFunding @Restored=1", transaction: tx));
        Assert.Equal("Quarantined", (await store.ReadAsync(owner, wallet, default)).Single(x => x.OperationId == fund).State);
        var newEpoch = await scenario.ConfigureAsync(generation);
        await scenario.ChangeWalletAsync(owner, wallet, address, "Reactivate", 2);
        Assert.Equal(52001, (await Assert.ThrowsAsync<SqlException>(
            () => store.ReserveAsync(owner, "Fund", Guid.NewGuid(), wallet, 3, null, newEpoch, default))).Number);
    });
}
