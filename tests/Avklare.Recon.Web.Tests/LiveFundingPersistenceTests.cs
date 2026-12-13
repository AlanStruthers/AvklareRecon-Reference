using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Portfolio;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    [Fact]
    public Task LiveFundingPersistsModeSinglePermitAndEvidenceWithMockDispatch() => WithFundingRollback(async scenario =>
    {
        var (owner, wallet, _) = await scenario.CreateWalletAsync();
        var store = scenario.Store;
        var generation = LiveManagedFunding.Generation;
        var epoch = await scenario.ConfigureAsync(generation);
        var op = Guid.NewGuid();
        await store.ReserveAsync(owner, "Fund", op, wallet, 1, null, epoch, default, live: true);
        Assert.Null(await store.ClaimAsync(epoch, default));
        var job = Assert.IsType<ManagedJob>(await store.ClaimAsync(epoch, default, live: true));
        Assert.Equal(op, job.OperationId);

        var adapter = new MockLiveAttempt();
        using var protector = new ManagedKeyProtection("mock", new byte[32]);
        var worker = new ManagedWalletWorker(store, null!, protector, new(true, epoch, generation, Live: true), adapter, adapter,
            NullLogger<ManagedWalletWorker>.Instance);
        await worker.RunAsync(job, default);
        Assert.Equal(1, adapter.Dispatches);
        var afterReceipt = (await store.ReadAsync(owner, wallet, default)).Single(row => row.OperationId == op);
        Assert.True(afterReceipt.Live);
        Assert.Equal("Unknown", afterReceipt.Receipt);

        var observation = Assert.IsType<ManagedJob>(await store.ClaimAsync(epoch, default, live: true));
        Assert.Equal(op, observation.OperationId);
        Assert.Equal("Observe", observation.Kind);
        Assert.Null(observation.AcknowledgedHash);
        await worker.RunAsync(observation, default);
        Assert.Equal("Observed", (await store.ReadAsync(owner, wallet, default)).Single(row => row.OperationId == op).Observation);
        Assert.Equal(new[] { "Observe", "Permit", "Receipt" },
            await scenario.AdminAsync((c, tx) => c.QueryAsync<string>(
                "SELECT Stage FROM managed.NetworkEvidence WHERE OperationId=@op AND PayloadHash=HASHBYTES('SHA2_256',Payload) ORDER BY Stage",
                new { op }, tx)));

        var lastPass = Assert.IsType<ManagedJob>(await store.ClaimAsync(epoch, default, live: true));
        Assert.Equal(op, lastPass.OperationId);
        await worker.RunAsync(lastPass, default);
        var final = (await store.ReadAsync(owner, wallet, default)).Single(row => row.OperationId == op);
        Assert.Equal("Unresolved", final.State);
        Assert.Equal("Observed", final.Observation);
        Assert.Equal(1, adapter.Dispatches);
    });

    [Theory]
    [InlineData("offline reservation replay")]
    [InlineData("offline permit")]
    [InlineData("missing permit evidence")]
    [InlineData("duplicate permit")]
    public Task LiveFundingRejectsInvalidPermitOrReplay(string rejected) => WithFundingRollback(async scenario =>
    {
        var (owner, wallet, _) = await scenario.CreateWalletAsync();
        var store = scenario.Store;
        var generation = LiveManagedFunding.Generation;
        var epoch = await scenario.ConfigureAsync(generation);
        var op = Guid.NewGuid();
        await store.ReserveAsync(owner, "Fund", op, wallet, 1, null, epoch, default, live: true);
        if (rejected == "offline reservation replay")
        {
            Assert.Equal(52002, (await Assert.ThrowsAsync<SqlException>(
                () => store.ReserveAsync(owner, "Fund", op, wallet, 1, null, epoch, default))).Number);
            return;
        }

        var job = Assert.IsType<ManagedJob>(await store.ClaimAsync(epoch, default, live: true));
        var permit = new { Epoch = epoch, Generation = generation, AnchorIndex = 80595L, AnchorHash = FundingHead };
        if (rejected == "duplicate permit")
        {
            var values = new { permit.Epoch, permit.Generation, permit.AnchorIndex, permit.AnchorHash, NetworkEvidence = "{}" };
            await store.WorkAsync(job, "Permit", values, default, live: true);
            Assert.Equal(52002, (await Assert.ThrowsAsync<SqlException>(
                () => store.WorkAsync(job, "Permit", values, default, live: true))).Number);
        }
        else
        {
            Assert.Equal(52002, (await Assert.ThrowsAsync<SqlException>(
                () => store.WorkAsync(job, "Permit", permit, default, live: rejected != "offline permit"))).Number);
        }
    });

    [Fact]
    public async Task ManagedRuntimeCannotReadLiveNetworkEvidence()
    {
        await using var blocked = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await blocked.ExecuteAsync("EXECUTE AS USER='Mission018ManagedRuntime'");
        try { await Assert.ThrowsAsync<SqlException>(() => blocked.ExecuteAsync("SELECT Payload FROM managed.NetworkEvidence")); }
        finally { await blocked.ExecuteAsync("REVERT"); }
    }

    private sealed class MockLiveAttempt : IManagedFundingTransport, IManagedFundingObserver
    {
        public int Dispatches { get; private set; }

        public Task<FundingAnchor> PinAsync(string generation, string address, string amountDrops, CancellationToken token) =>
            Task.FromResult(new FundingAnchor(generation, 80595, FundingHead, "{\"kind\":\"mock-checkpoint\"}"));

        public Task<FundingReceipt> FundAsync(string address, string amountDrops, CancellationToken token)
        {
            Dispatches++;
            return Task.FromResult(new FundingReceipt("Unknown", null, "{\"kind\":\"mock-timeout\"}"));
        }

        public Task<FundingObservation> ObserveAsync(string address, FundingAnchor anchor, string? acknowledgedHash, CancellationToken token) =>
            Task.FromResult(new FundingObservation("Observed", FundingHash, FundingLedger, 80596, address, Address,
                "100", "12", "{\"kind\":\"mock-observation\"}"));
    }
}
