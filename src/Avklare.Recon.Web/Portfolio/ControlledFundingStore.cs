using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Portfolio;

internal interface IControlledFundingStore
{
    Task CheckAsync(ControlledFundingPlan plan, bool start, CancellationToken token);
    Task<IReadOnlyList<ManagedOperation>> ReadAsync(ControlledFundingPlan plan, CancellationToken token);
    Task ReserveAsync(ControlledFundingPlan plan, bool fund, CancellationToken token);
    Task<ManagedJob?> ClaimAsync(ControlledFundingPlan plan, Guid operation, bool observeOnly, CancellationToken token);
}

// The operator connection only verifies readiness and locks policy checks. All durable
// managed writes execute the reviewed procedures under the restricted test runtime role.
internal sealed class ControlledFundingStore
    (DeploymentDatabase guard, ManagedWalletDatabase runtime, PortfolioActor actor) : IControlledFundingStore
{
    internal const string Target = "AvklareRecon_IdentityTest";
    internal const string Release = "0BA82CB31351CEB4229552B71F4756BC6FA3C0ED883EA57135E961EC3C486176";
    private const string Principal = "Mission018ManagedRuntime";
    private const string Impersonate = "EXECUTE AS USER='Mission018ManagedRuntime'";

    internal static ControlledFundingStore Open(string sql, PortfolioActor actor)
    {
        var local = new SqlConnectionStringBuilder(sql) { Pooling = false }.ConnectionString;
        var guard = new DeploymentDatabase(local, new("ALGIEBA", "ALGIEBA", Target, "dbo",
            DeploymentAuthorization.CuratedStream, DeploymentOperation.Upgrade, DeploymentMode.LocalValidation, Release, 28));
        var runtime = new ManagedWalletDatabase(local, RuntimeAuthorization,
            async (c, token) => await c.ExecuteAsync(new CommandDefinition(Impersonate, cancellationToken: token)));
        return new(guard, runtime, actor);
    }

    internal ManagedWalletDatabase Runtime => runtime;
    private static IdentityAuthorization RuntimeAuthorization => new("ALGIEBA", "ALGIEBA", Target, Principal, Release, true);

    public async Task CheckAsync(ControlledFundingPlan plan, bool start, CancellationToken token)
    {
        await InScopeAsync(plan, start, async (c, tx) =>
        {
            var authorized = await c.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM [identity].AspNetUsers u
                JOIN [identity].AspNetUserRoles ur ON ur.UserId=u.Id JOIN [identity].AspNetRoles r ON r.Id=ur.RoleId
                WHERE u.Id=@Owner AND u.IsActive=1 AND r.Name IN('Administrator','Accountant')
                  AND u.SecurityStamp COLLATE Latin1_General_100_BIN2=@Stamp COLLATE Latin1_General_100_BIN2;
                """, new { plan.Owner, Stamp = actor.SessionStamp }, tx, cancellationToken: token));
            if (authorized != 1) throw new InvalidOperationException("The C2 owner authority could not be verified.");
            if (start)
            {
                var capacity = await c.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT CASE WHEN
                        (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Create')<256
                        AND (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Fund')<128
                        AND (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Create' AND OwnerId=@Owner)<30
                        AND (SELECT COUNT(*) FROM managed.Operation WHERE State IN('Queued','Leased','Dispatch','Awaiting','Observing'))<2
                        AND NOT EXISTS(SELECT 1 FROM managed.Operation WHERE OwnerId=@Owner
                            AND State IN('Queued','Leased','Dispatch','Awaiting','Observing'))
                        AND (SELECT COUNT(*) FROM managed.Operation WHERE DispatchedUtc>=CONVERT(date,SYSUTCDATETIME()))<10
                        AND NOT EXISTS(SELECT 1 FROM managed.Operation WHERE OwnerId=@Owner AND DispatchedUtc>=CONVERT(date,SYSUTCDATETIME()))
                        AND NOT EXISTS(SELECT 1 FROM managed.Operation WHERE Epoch=@Epoch OR WalletId=@Wallet
                            OR OperationId IN(@Create,@Fund))
                        AND NOT EXISTS(SELECT 1 FROM portfolio.Wallet WHERE WalletId=@Wallet)
                        AND EXISTS(SELECT 1 FROM portfolio.Policy p WHERE p.PolicyId=1
                            AND (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@Owner AND State<>'Retired')
                                < CASE WHEN p.Mode='HostedDemo' AND p.WalletLimit>3 THEN 3 ELSE p.WalletLimit END
                            AND (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@Owner)<p.RetainedWalletLimit)
                    THEN 1 ELSE 0 END;
                    """, plan, tx, cancellationToken: token));
                if (capacity != 1) throw new InvalidOperationException("The C2 owner, plan or installation has insufficient capacity.");
            }
            return true;
        }, token);
        // Prove the actual restricted runtime can use the configured authority before any mutation.
        await ReadAsync(plan, token);
    }

    public Task<IReadOnlyList<ManagedOperation>> ReadAsync(ControlledFundingPlan plan, CancellationToken token)
    {
        CheckOwner(plan);
        return runtime.ReadAsync(actor, plan.Wallet, token);
    }

    public Task ReserveAsync(ControlledFundingPlan plan, bool fund, CancellationToken token) =>
        InScopeAsync(plan, true, async (c, tx) =>
        {
            var store = await RestrictedAsync(c, tx, token);
            await store.ReserveAsync(actor, fund ? "Fund" : "Create", fund ? plan.Fund : plan.Create, plan.Wallet,
                fund ? 1 : null, fund ? null : "C2 disposable Testnet wallet", fund ? plan.Epoch : null, token, live: fund);
            return true;
        }, token);

    public Task<ManagedJob?> ClaimAsync(ControlledFundingPlan plan, Guid operation, bool observeOnly, CancellationToken token)
    {
        CheckOwner(plan);
        if (operation != plan.Fund && (operation != plan.Create || observeOnly))
            throw new InvalidOperationException("The operation is outside the approved C2 plan.");
        return runtime.ClaimScopedAsync(actor, operation, plan.Wallet, operation == plan.Fund ? plan.Epoch : null, observeOnly, token);
    }

    private void CheckOwner(ControlledFundingPlan plan)
    {
        if (plan.Owner != actor.UserId) throw new InvalidOperationException("The C2 owner does not match the plan.");
    }

    private static async Task<ManagedWalletDatabase> RestrictedAsync(SqlConnection c, SqlTransaction tx, CancellationToken token)
    {
        await c.ExecuteAsync(new CommandDefinition(Impersonate, transaction: tx, cancellationToken: token));
        return new(c.ConnectionString, RuntimeAuthorization, testPrincipal: null, validationTransaction: tx);
    }

    private async Task<T> InScopeAsync<T>(ControlledFundingPlan plan, bool mutationChecks,
        Func<SqlConnection, SqlTransaction, Task<T>> action, CancellationToken token)
    {
        CheckOwner(plan);
        await using var c = await guard.OpenMigrationAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(token);
        await RequireScopeAsync(c, tx, plan, mutationChecks, token);
        var result = await action(c, tx);
        await tx.CommitAsync(token);
        return result;
    }

    internal static async Task RequireScopeAsync(SqlConnection c, SqlTransaction tx, ControlledFundingPlan plan,
        bool mutationChecks, CancellationToken token)
    {
        var allowed = await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @lock int;
            EXEC @lock=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',
                @LockOwner='Transaction',@LockTimeout=10000;
            IF @lock<0 THROW 52002,'C2 scope lock unavailable.',1;
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.AvklareDeploymentRelease
                WHERE Stream='avklare-curated-v1' AND Version=28 AND ManifestHash=@Release)
                AND (@MutationChecks=0 OR EXISTS(SELECT 1 FROM managed.Policy WHERE Id=1 AND Generation=@Generation
                    AND FundingEpoch=@Epoch AND AmountDrops=@Amount)) THEN 1 ELSE 0 END;
            """, new { Release, Generation = LiveManagedFunding.Generation, plan.Epoch, Amount = ControlledFundingPlan.AmountDrops,
                MutationChecks = mutationChecks }, tx, cancellationToken: token));
        if (allowed != 1) throw new InvalidOperationException("The C2 release or funding policy is unavailable.");
    }
}
