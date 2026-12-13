using System.Data;
using Avklare.Recon.Application;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public sealed class ManagedWalletDatabase : IGuidedDemoStore, IManagedWalletOperations
{
    private readonly string _connection;
    private readonly IdentityAuthorization _authorization;
    private readonly Func<SqlConnection, CancellationToken, Task>? _testPrincipal;
    private readonly SqlTransaction? _validationTransaction;

    public ManagedWalletDatabase(string connection, IdentityAuthorization authorization) : this(connection, authorization, null) { }

    internal ManagedWalletDatabase(string connection, IdentityAuthorization authorization,
        Func<SqlConnection, CancellationToken, Task>? testPrincipal, SqlTransaction? validationTransaction = null)
    {
        _ = new IdentityDatabase(connection, authorization, testPrincipal);
        _connection = new SqlConnectionStringBuilder(connection) { Enlist = false, ConnectRetryCount = 0, Pooling = testPrincipal is null }.ConnectionString;
        _authorization = authorization;
        _testPrincipal = testPrincipal;
        if (validationTransaction is not null && (!authorization.LocalValidation || testPrincipal is not null))
            throw new InvalidOperationException("Transaction borrowing requires a local validation session with its runtime principal already set.");
        _validationTransaction = validationTransaction;
    }

    private async Task<T> ExecuteAsync<T>(Func<SqlConnection, SqlTransaction?, Task<T>> action, CancellationToken token)
    {
        if (_validationTransaction is { } tx)
        {
            var borrowed = tx.Connection ?? throw new InvalidOperationException("Managed validation transaction has ended.");
            await ValidateAsync(borrowed, tx, token);
            return await action(borrowed, tx);
        }

        await using var c = new SqlConnection(_connection);
        await c.OpenAsync(token);
        await ValidateAsync(c, null, token);
        return await action(c, null);
    }

    private async Task ValidateAsync(SqlConnection c, SqlTransaction? tx, CancellationToken token)
    {
        CommandDefinition Query(string sql) => new(sql, transaction: tx, cancellationToken: token);
        var target = await c.QuerySingleAsync<(string Server, string Database)>(Query(
            "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),DB_NAME()"));
        if (!target.Server.Equals(_authorization.Server, StringComparison.OrdinalIgnoreCase) || target.Database != _authorization.Database)
            throw new InvalidOperationException("Managed wallet target mismatch.");
        if (_testPrincipal is not null) await _testPrincipal(c, token);
        if (await c.ExecuteScalarAsync<string>(Query("SELECT USER_NAME()")) != _authorization.Principal)
            throw new InvalidOperationException("Managed wallet principal mismatch.");
        var release = await c.QuerySingleAsync<(int Version, string Hash)>(Query(
            "SELECT Version,ManifestHash FROM dbo.AvklareDeploymentRelease WHERE Stream='avklare-curated-v1'"));
        if (release.Version is not (27 or 28 or 29 or 30) || release.Hash != _authorization.ReleaseHash)
            throw new InvalidOperationException("Managed wallet requires its authorized release.");
        await ManagedWalletSecurity.ValidateRuntimeAsync(c, token, release.Version, tx);
    }

    public async Task<IReadOnlyList<ManagedOperation>> ReadAsync(PortfolioActor actor, Guid? wallet, CancellationToken token)
    {
        return await ExecuteAsync<IReadOnlyList<ManagedOperation>>(async (c, tx) => (await c.QueryAsync<ManagedOperation>(Command("managed.Owner", new
        {
            ActorId = actor.UserId, actor.SessionStamp, Action = "Read", WalletId = wallet
        }, tx, token))).AsList(), token);
    }

    public async Task ReserveAsync(PortfolioActor actor, string action, Guid operation, Guid wallet,
        long? version, string? label, Guid? epoch, CancellationToken token, bool live = false)
    {
        await ExecuteAsync((c, tx) => c.ExecuteAsync(Command("managed.Owner", new
        {
            ActorId = actor.UserId, actor.SessionStamp, Action = action, OperationId = operation,
            WalletId = wallet, Version = version, Label = label, Epoch = epoch, Live = live
        }, tx, token)), token);
    }

    public async Task<ManagedJob?> ClaimAsync(Guid? epoch, CancellationToken token, bool live = false)
    {
        return await ExecuteAsync((c, tx) => c.QuerySingleOrDefaultAsync<ManagedJob>(
            Command("managed.Work", new { Action = "Claim", Epoch = epoch, Live = live }, tx, token)), token);
    }

    internal Task<ManagedJob?> ClaimScopedAsync(PortfolioActor actor, Guid operation, Guid wallet, Guid? epoch,
        bool observeOnly, CancellationToken token) =>
        ExecuteAsync((c, tx) => c.QuerySingleOrDefaultAsync<ManagedJob>(Command("managed.ClaimScoped", new
        {
            ActorId = actor.UserId, actor.SessionStamp, OperationId = operation, WalletId = wallet, Epoch = epoch, ObserveOnly = observeOnly
        }, tx, token)), token);

    public async Task WorkAsync(ManagedJob job, string action, object? values, CancellationToken token, bool live = false)
    {
        var args = new DynamicParameters(new { Action = action, job.OperationId, job.Fence, Live = live });
        if (values is not null) args.AddDynamicParams(values);
        await ExecuteAsync((c, tx) => c.ExecuteAsync(Command("managed.Work", args, tx, token)), token);
    }

    Task<IReadOnlyList<DemoCaptureRow>> IGuidedDemoStore.ReadDemoAsync(PortfolioActor actor, Guid? run, CancellationToken token) =>
        ExecuteAsync<IReadOnlyList<DemoCaptureRow>>(async (c, tx) => (await c.QueryAsync<DemoCaptureRow>(
            Command("managed.GuidedDemo", new { ActorId = actor.UserId, actor.SessionStamp, Action = "Read", RunId = run },
                tx, token))).AsList(), token);

    Task<DemoFundingSnapshot> IGuidedDemoStore.PrepareDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB,
        Guid epoch, CancellationToken token) =>
        ExecuteAsync((c, tx) => c.QuerySingleAsync<DemoFundingSnapshot>(Command("managed.GuidedDemo",
            new { ActorId = actor.UserId, actor.SessionStamp, Action = "Prepare", RunId = run, FundingA = fundingA,
                FundingB = fundingB, Epoch = epoch }, tx, token)), token);

    Task IGuidedDemoStore.SealDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB,
        Guid epoch, byte[] fundingHash, string capture, CancellationToken token) =>
        ExecuteAsync((c, tx) => c.ExecuteAsync(Command("managed.GuidedDemo",
            new { ActorId = actor.UserId, actor.SessionStamp, Action = "Seal", RunId = run, FundingA = fundingA,
                FundingB = fundingB, Epoch = epoch, FundingHash = fundingHash, Capture = capture }, tx, token)), token);

    private static CommandDefinition Command(string name, object parameters, SqlTransaction? tx, CancellationToken token) =>
        new(name, parameters, transaction: tx, commandType: CommandType.StoredProcedure, cancellationToken: token);
}
