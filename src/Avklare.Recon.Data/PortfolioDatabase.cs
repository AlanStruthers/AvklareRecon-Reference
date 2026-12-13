using Avklare.Recon.Application;
using Dapper;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace Avklare.Recon.Data;

// Separate capability: cannot be supplied to a financial store or Identity EF context.
public sealed class PortfolioDatabase
{
    private readonly IdentityAuthorization _authorization;
    private readonly string _connection;
    private readonly Func<SqlConnection,CancellationToken,Task>? _testPrincipal;
    public PortfolioDatabase(string connection, IdentityAuthorization authorization) : this(connection,authorization,null) { }
    internal PortfolioDatabase(string connection,IdentityAuthorization authorization,Func<SqlConnection,CancellationToken,Task>? testPrincipal)
    {
        // Share only transport/target validation, never Identity persistence authority.
        _ = new IdentityDatabase(connection,authorization,testPrincipal);
        var cs=new SqlConnectionStringBuilder(connection){Enlist=false,ConnectRetryCount=0};
        if(testPrincipal is not null) cs.Pooling=false;
        _connection=cs.ConnectionString; _authorization=authorization; _testPrincipal=testPrincipal;
    }
    public async Task<SqlConnection> OpenAsync(CancellationToken token=default)
    {
        var c=new SqlConnection(_connection);
        try
        {
            await c.OpenAsync(token);
            var target=await c.QuerySingleAsync<(string Server,string Database)>(new CommandDefinition("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),DB_NAME()",cancellationToken:token));
            if(!target.Server.Equals(_authorization.Server,StringComparison.OrdinalIgnoreCase) || target.Database!=_authorization.Database)
                throw new InvalidOperationException("Portfolio SQL target mismatch.");
            if(_testPrincipal is not null) await _testPrincipal(c,token);
            if(await c.ExecuteScalarAsync<string>(new CommandDefinition("SELECT USER_NAME()",cancellationToken:token))!=_authorization.Principal)
                throw new InvalidOperationException("Portfolio SQL principal mismatch.");
            var release=await c.QuerySingleAsync<(int Version,string Hash)>(new CommandDefinition("SELECT Version,ManifestHash FROM dbo.AvklareDeploymentRelease WHERE Stream='avklare-curated-v1'",cancellationToken:token));
            if(release.Version is not (21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30) || release.Hash!=_authorization.ReleaseHash ||
                _authorization.WebRuntime && release.Version < WebRuntimeSecurity.Release) throw new InvalidOperationException("Portfolio requires authorized portfolio release.");
            if (_authorization.WebRuntime)
            {
                await WebRuntimeSecurity.ValidateRuntimeAsync(c, token);
                await PortfolioSecurity.ValidateSchemaAsync(c, token: token, version: release.Version, webRuntime: true);
            }
            else await PortfolioSecurity.ValidateRuntimeAsync(c, token, release.Version);
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }
}

public sealed class SqlWalletPortfolio(PortfolioDatabase database):IWalletPortfolio
{
    public async Task<IReadOnlyList<PortfolioWallet>> ReadAsync(PortfolioActor actor,Guid? walletId=null,CancellationToken token=default)
    {
        await using var c=await database.OpenAsync(token);
        return (await c.QueryAsync<PortfolioWallet>(Read(actor,"Wallets",walletId,token))).AsList();
    }
    public async Task<IReadOnlyList<OpeningRevision>> RevisionsAsync(PortfolioActor actor,Guid walletId,CancellationToken token=default)
    {
        await using var c=await database.OpenAsync(token);
        return (await c.QueryAsync<OpeningRevision>(Read(actor,"Revisions",walletId,token))).AsList();
    }
    public async Task<IReadOnlyList<PortfolioSample>> SamplesAsync(PortfolioActor actor,CancellationToken token=default)
    {
        await using var c=await database.OpenAsync(token);
        return (await c.QueryAsync<PortfolioSample>(Read(actor,"Samples",null,token))).AsList();
    }
    private static CommandDefinition Read(PortfolioActor actor,string kind,Guid? walletId,CancellationToken token)=>new("portfolio.ReadPortfolio",
        new{ActorId=actor.UserId,actor.SessionStamp,Kind=kind,WalletId=walletId},commandType:CommandType.StoredProcedure,cancellationToken:token);
    public async Task<PortfolioWallet> ExecuteAsync(PortfolioActor actor,WalletCommand command,CancellationToken token=default)
    {
        await using var c=await database.OpenAsync(token);
        var result=await c.QuerySingleAsync<string>(new CommandDefinition("portfolio.Mutate",new {
            ActorId=actor.UserId,actor.SessionStamp,command.OperationId,command.Action,command.WalletId,command.ExpectedVersion,
            command.Address,command.Label,command.OpeningDate,Balances=JsonSerializer.Serialize(command.Balances)},commandType:CommandType.StoredProcedure,cancellationToken:token));
        return JsonSerializer.Deserialize<PortfolioWallet>(result)!;
    }
}
