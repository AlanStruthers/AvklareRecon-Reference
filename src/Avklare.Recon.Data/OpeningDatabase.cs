using System.Data;
using System.Text.Json;
using Avklare.Recon.Application;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

// A capability for one role only; never a general financial connection factory.
public sealed class OpeningDatabase
{
    private readonly string _connection;
    private readonly IdentityAuthorization _authorization;
    private readonly bool _worker;
    private readonly Func<SqlConnection, CancellationToken, Task>? _testPrincipal;
    public OpeningDatabase(string connection, IdentityAuthorization authorization, bool worker = false) : this(connection, authorization, worker, null) { }
    internal OpeningDatabase(string connection, IdentityAuthorization authorization, bool worker, Func<SqlConnection, CancellationToken, Task>? testPrincipal)
    {
        if (worker && authorization.WebRuntime) throw new ArgumentException("The Web identity cannot run opening work.");
        _ = new IdentityDatabase(connection, authorization, testPrincipal);
        _connection = new SqlConnectionStringBuilder(connection) { Enlist = false, ConnectRetryCount = 0, Pooling = testPrincipal is null }.ConnectionString;
        _authorization = authorization; _worker = worker; _testPrincipal = testPrincipal;
    }
    public async Task<SqlConnection> OpenAsync(CancellationToken token = default)
    {
        var c = new SqlConnection(_connection);
        try
        {
            await c.OpenAsync(token);
            var target = await c.QuerySingleAsync<(string Server, string Database)>(new CommandDefinition("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),DB_NAME()", cancellationToken: token));
            if (!target.Server.Equals(_authorization.Server, StringComparison.OrdinalIgnoreCase) || target.Database != _authorization.Database) throw new InvalidOperationException("Opening target mismatch.");
            if (_testPrincipal is not null) await _testPrincipal(c, token);
            if (await c.ExecuteScalarAsync<string>(new CommandDefinition("SELECT USER_NAME()", cancellationToken: token)) != _authorization.Principal) throw new InvalidOperationException("Opening principal mismatch.");
            var release = await c.QuerySingleAsync<(int Version, string Hash)>(new CommandDefinition("SELECT Version,ManifestHash FROM dbo.AvklareDeploymentRelease WHERE Stream='avklare-curated-v1'", cancellationToken: token));
            if (release.Version is not (24 or 25 or 26 or 27 or 28 or 29 or 30) || release.Hash != _authorization.ReleaseHash ||
                _authorization.WebRuntime && release.Version < WebRuntimeSecurity.Release)
                throw new InvalidOperationException("Opening requires authorized opening release.");
            if (_authorization.WebRuntime)
            {
                await WebRuntimeSecurity.ValidateRuntimeAsync(c, token);
                await OpeningSecurity.ValidateSchemaAsync(c, token: token, version: release.Version, webRuntime: true);
            }
            else await OpeningSecurity.ValidateRuntimeAsync(c, _worker, token, release.Version);
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
}
public sealed class SqlOpeningObservations(OpeningDatabase database) : IOpeningObservations
{
    private async Task<IReadOnlyList<T>> Owner<T>(PortfolioActor actor, string action, Guid? operation, Guid? wallet, long? version, Guid? job, CancellationToken token)
    {
        await using var c = await database.OpenAsync(token);
        return (await c.QueryAsync<T>(new CommandDefinition("opening.Owner", new { ActorId = actor.UserId, actor.SessionStamp, Action = action,
            OperationId = operation, WalletId = wallet, ExpectedVersion = version, JobId = job }, commandType: CommandType.StoredProcedure, cancellationToken: token))).AsList();
    }
    public async Task<OpeningJob> ReserveAsync(PortfolioActor actor, Guid operationId, Guid walletId, long version, CancellationToken token = default) =>
        (await Owner<OpeningJob>(actor, "Reserve", operationId, walletId, version, null, token)).Single();
    public Task<IReadOnlyList<OpeningJob>> ReadAsync(PortfolioActor actor, Guid walletId, CancellationToken token = default) => Owner<OpeningJob>(actor, "Read", null, walletId, null, null, token);
    public Task<IReadOnlyList<OpeningSelection>> SelectionsAsync(PortfolioActor actor, Guid walletId, CancellationToken token = default) => Owner<OpeningSelection>(actor, "Selections", null, walletId, null, null, token);
    public async Task AcceptAsync(PortfolioActor actor, Guid operationId, Guid jobId, CancellationToken token = default) => await Owner<int>(actor, "Accept", operationId, null, null, jobId, token);
}
public sealed class SqlOpeningWork(OpeningDatabase database) : IOpeningWork
{
    private async Task<IReadOnlyList<T>> Work<T>(object args, CancellationToken token)
    {
        await using var c = await database.OpenAsync(token);
        try { return (await c.QueryAsync<T>(new CommandDefinition("opening.Work", args, commandType: CommandType.StoredProcedure, cancellationToken: token))).AsList(); }
        catch (SqlException e) when (e.Number is 51904 or 51905) { throw new InvalidDataException("Opening work refused by authority, deadline or budget.", e); }
    }
    public async Task<OpeningJob?> ClaimAsync(Guid worker, CancellationToken token = default) => (await Work<OpeningJob>(new { Action = "Claim", Worker = worker }, token)).SingleOrDefault();
    public async Task<long> DispatchAsync(Guid worker, OpeningJob job, string probe, byte[] request, CancellationToken token) =>
        (await Work<long>(new { Action = "Dispatch", Worker = worker, job.JobId, job.Fence, Probe = probe, Request = request }, token)).Single();
    public async Task RecordAsync(Guid worker, OpeningJob job, long attempt, byte[]? response, string? failure, CancellationToken token) =>
        await Work<int>(new { Action = "Record", Worker = worker, job.JobId, job.Fence, Attempt = attempt, Response = response, Failure = failure }, token);
    public async Task PublishAsync(Guid worker, OpeningJob job, OpeningResult result, CancellationToken token) =>
        await Work<int>(new { Action = "Publish", Worker = worker, job.JobId, job.Fence, Result = JsonSerializer.Serialize(result) }, token);
}
