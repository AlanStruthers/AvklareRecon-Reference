using Avklare.Recon.Application;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Portfolio;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class ControlledFundingTests
{
    private static ControlledFundingPlan NewPlan() =>
        new("fixture-owner", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData("Production", "C2-OWNER-APPROVED-10000000", true, false)]
    [InlineData("LocalValidation", "C2-OWNER-APPROVED-1000000", true, false)]
    [InlineData("LocalValidation", "C2-OWNER-APPROVED-10000000", false, false)]
    [InlineData("LocalValidation", "C2-OWNER-APPROVED-10000000", true, true)]
    public void ExecutionRequiresExactLocalInteractiveGate(string? environment, string? approval, bool interactive, bool enabled) =>
        Assert.Equal(enabled, ControlledFundingCommand.Enabled(environment, approval, interactive));

    [Fact]
    public void AttemptIsWriteOnceAndInvalidMarkerStopsRecovery()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "attempt.json");
        try
        {
            var plan = NewPlan();
            ControlledFundingCommand.WriteAttempt(path, plan);
            Assert.Throws<IOException>(() => ControlledFundingCommand.WriteAttempt(path, NewPlan()));
            Assert.Equal(plan, ControlledFundingCommand.ReadAttempt(path));
            File.WriteAllText(path, "{");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => ControlledFundingCommand.ReadAttempt(path));
            Assert.Throws<IOException>(() => ControlledFundingCommand.WriteAttempt(path, NewPlan()));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task OneStartCreatesOneWalletAndDispatchesOnceWhenAcknowledgementIsUnknown()
    {
        var s = new Fixture(NewPlan());
        var result = await s.Run.StartAsync(s.Plan, default);
        Assert.Equal("Unknown", result!.Receipt);
        Assert.Equal("Observed", result.Observation);
        Assert.Equal("Unresolved", result.State);
        Assert.Equal(new[] { "Create", "Fund", "Observe", "Observe" }, s.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Run.StartAsync(s.Plan, default));
        Assert.Equal(result, await s.Run.ObserveAsync(s.Plan, default));
        Assert.Equal(1, s.Calls.Count(c => c == "Fund"));
    }

    [Fact]
    public async Task CancelledDispatchCanOnlyResumeObservation()
    {
        var s = new Fixture(NewPlan()) { LoseDispatch = true };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Run.StartAsync(s.Plan, default));
        Assert.Equal(new[] { "Create", "Fund" }, s.Calls);
        Assert.Equal("Unresolved", (await s.Run.ObserveAsync(s.Plan, default))!.State);
        Assert.Equal(new[] { "Create", "Fund", "Observe", "Observe" }, s.Calls);
        Assert.Equal(TimeSpan.FromSeconds(16), s.Pauses[0]);
    }

    [Fact]
    public async Task ResumeNeverDispatchesAQueuedOrMissingIntent()
    {
        var s = new Fixture(NewPlan()) { Amount = "9999999" };
        Assert.Null(await s.Run.ObserveAsync(s.Plan, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Run.StartAsync(s.Plan, default));
        Assert.Equal("Leased", (await s.Run.ObserveAsync(s.Plan, default))!.State);
        Assert.Equal(new[] { "Create" }, s.Calls);
        Assert.Empty(s.Pauses);
    }

    [Fact]
    public async Task RecoveredClaimCannotBecomeAFundingDispatch()
    {
        var s = new Fixture(NewPlan()) { LoseDispatch = true };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Run.StartAsync(s.Plan, default));
        s.WrongClaim = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Run.ObserveAsync(s.Plan, default));
        Assert.Equal(new[] { "Create", "Fund" }, s.Calls);
    }

    [Fact]
    public async Task CancellationBeforeWorkerPreventsDispatch()
    {
        using var cancel = new CancellationTokenSource();
        var s = new Fixture(NewPlan()) { BeforeFundingClaim = cancel.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Run.StartAsync(s.Plan, cancel.Token));
        Assert.Equal(new[] { "Create" }, s.Calls);
    }

    private sealed class Fixture(ControlledFundingPlan plan) : IControlledFundingStore
    {
        private const string Address = "rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh";
        private ManagedOperation? _create;
        private ManagedOperation? _fund;
        private int _passes;
        public ControlledFundingPlan Plan => plan;
        public List<string> Calls { get; } = [];
        public List<TimeSpan> Pauses { get; } = [];
        public bool LoseDispatch { get; init; }
        public bool WrongClaim { get; set; }
        public Action? BeforeFundingClaim { get; init; }
        public string Amount { get; init; } = ControlledFundingPlan.Amount;
        public ControlledFundingRun Run => new(this, WorkAsync, (delay, _) => { Pauses.Add(delay); return Task.CompletedTask; });

        public Task CheckAsync(ControlledFundingPlan scope, bool start, CancellationToken token)
        {
            if (start && _create is not null) throw new InvalidOperationException("Attempt already reserved.");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ManagedOperation>> ReadAsync(ControlledFundingPlan scope, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ManagedOperation>>(new[] { _create, _fund }.OfType<ManagedOperation>().ToArray());

        public Task ReserveAsync(ControlledFundingPlan scope, bool fund, CancellationToken token)
        {
            var row = new ManagedOperation(fund ? plan.Fund : plan.Create, plan.Wallet, "Queued", Address, 1,
                null, null, null, null, false, fund);
            if (fund) _fund = row;
            else _create = row;
            return Task.CompletedTask;
        }

        public Task<ManagedJob?> ClaimAsync(ControlledFundingPlan scope, Guid operation, bool observeOnly, CancellationToken token)
        {
            var kind = operation == plan.Create ? "Create" : observeOnly ? "Observe" : "Fund";
            if (kind == "Fund")
            {
                _fund = _fund! with { State = "Leased" };
                BeforeFundingClaim?.Invoke();
            }
            if (WrongClaim) kind = "Fund";
            return Task.FromResult<ManagedJob?>(new(operation, plan.Wallet, plan.Owner, kind, 1, Address,
                LiveManagedFunding.Generation, 80595, new string('A', 64), Amount, null));
        }

        private Task WorkAsync(ManagedJob job, CancellationToken token)
        {
            Calls.Add(job.Kind);
            if (job.Kind == "Create") _create = _create! with { State = "Done" };
            if (job.Kind == "Fund")
            {
                _fund = _fund! with { State = LoseDispatch ? "Dispatch" : "Awaiting", Receipt = LoseDispatch ? null : "Unknown" };
                if (LoseDispatch) throw new OperationCanceledException("Simulated lost acknowledgement.");
            }
            if (job.Kind == "Observe")
                _fund = _fund! with { State = ++_passes == 2 ? "Unresolved" : "Awaiting", Receipt = "Unknown", Observation = "Observed" };
            return Task.CompletedTask;
        }
    }
}
