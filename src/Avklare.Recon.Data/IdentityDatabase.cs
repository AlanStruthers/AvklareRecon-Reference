using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public sealed record IdentityAuthorization(string Endpoint, string Server, string Database, string Principal,
    string ReleaseHash, bool LocalValidation = false, bool WebRuntime = false, bool SharedMemoryDevelopment = false);

// Deliberately not ISqlConnectionFactory: financial stores cannot accept this boundary.
public sealed class IdentityDatabase
{
    public const string RuntimeRole = "AvklareIdentityRuntime";
    private readonly string _connection;
    private readonly IdentityAuthorization _authorization;
    private readonly Func<SqlConnection,CancellationToken,Task>? _testPrincipal;
    public IdentityDatabase(string connection, IdentityAuthorization authorization)
        : this(connection, authorization, null) { }
    internal IdentityDatabase(string connection, IdentityAuthorization auth, Func<SqlConnection,CancellationToken,Task>? testPrincipal)
    {
        var cs = new SqlConnectionStringBuilder(connection);
        var validSharedMemory = auth.SharedMemoryDevelopment && auth.WebRuntime && auth.LocalValidation &&
            OperatingSystem.IsWindows() && Environment.MachineName.Equals("ALGIEBA", StringComparison.OrdinalIgnoreCase) &&
            auth.Endpoint.Equals("lpc:ALGIEBA", StringComparison.OrdinalIgnoreCase) && auth.Database == "AvklareRecon_IdentityTest" &&
            !cs.IntegratedSecurity && cs.UserID == auth.Principal && cs.Password.Length != 0;
        if (new[] {auth.Endpoint,auth.Server,auth.Database,auth.Principal,auth.ReleaseHash}.Any(string.IsNullOrWhiteSpace) ||
            auth.ReleaseHash.Length!=64 || !auth.ReleaseHash.All(Uri.IsHexDigit) ||
            !cs.DataSource.Equals(auth.Endpoint,StringComparison.OrdinalIgnoreCase) || cs.InitialCatalog!=auth.Database ||
            cs.AttachDBFilename.Length!=0 || cs.FailoverPartner.Length!=0 ||
            !cs.Encrypt.Equals(SqlConnectionEncryptOption.Mandatory) && !cs.Encrypt.Equals(SqlConnectionEncryptOption.Strict) ||
            cs.TrustServerCertificate && !auth.LocalValidation || testPrincipal is not null && !auth.LocalValidation ||
            auth.SharedMemoryDevelopment && !validSharedMemory ||
            auth.LocalValidation && ((!validSharedMemory && !auth.Endpoint.Equals("ALGIEBA",StringComparison.OrdinalIgnoreCase)) ||
                !auth.Server.Equals("ALGIEBA",StringComparison.OrdinalIgnoreCase) ||
                auth.Database is not ("AvklareRecon_Test" or "AvklareRecon_DeploymentTest" or "AvklareRecon_IdentityTest") ||
                !validSharedMemory && (!cs.IntegratedSecurity || cs.UserID.Length!=0 || cs.Password.Length!=0)))
            throw new ArgumentException("Identity target, transport or authorization is invalid.");
        cs.Enlist=false; cs.ConnectRetryCount=0;
        if (testPrincipal is not null) cs.Pooling=false;
        _connection=cs.ConnectionString; _authorization=auth; _testPrincipal=testPrincipal;
    }
    public SqlConnection CreateConnection() => new(_connection);
    public async Task VerifyAsync(SqlConnection connection, CancellationToken token = default)
    {
        var actual=await connection.QuerySingleAsync<(string Server,string Database,string Principal)>(new CommandDefinition(
            "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),DB_NAME(),USER_NAME()",cancellationToken:token));
        if (!actual.Server.Equals(_authorization.Server,StringComparison.OrdinalIgnoreCase) || actual.Database!=_authorization.Database)
            throw new InvalidOperationException("Identity SQL target mismatch.");
        if (_authorization.SharedMemoryDevelopment &&
            await connection.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT CONVERT(nvarchar(40),CONNECTIONPROPERTY('net_transport'))",cancellationToken:token)) != "Shared memory")
            throw new InvalidOperationException("Development SQL must use local shared memory.");
        if (_testPrincipal is not null) await _testPrincipal(connection,token);
        if (await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT USER_NAME()",cancellationToken:token))!=_authorization.Principal)
            throw new InvalidOperationException("Identity SQL principal mismatch.");
        var release=await connection.QuerySingleAsync<(int Version,string ManifestHash)>(new CommandDefinition(
            "SELECT Version,ManifestHash FROM dbo.AvklareDeploymentRelease WHERE Stream='avklare-curated-v1'",cancellationToken:token));
        if (release.Version is not (18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30) || release.ManifestHash!=_authorization.ReleaseHash ||
            _authorization.WebRuntime && release.Version < WebRuntimeSecurity.Release)
            throw new InvalidOperationException("Identity requires the independently authorized Identity release.");
        if (_authorization.WebRuntime)
        {
            await WebRuntimeSecurity.ValidateRuntimeAsync(connection, token);
            await IdentitySecurity.ValidateSchemaAsync(connection, token: token, version: release.Version, webRuntime: true);
        }
        else await IdentitySecurity.ValidateRuntimeAsync(connection, token, release.Version);
    }
}
