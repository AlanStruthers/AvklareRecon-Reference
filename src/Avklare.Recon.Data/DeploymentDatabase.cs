using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public enum DeploymentOperation { Initialize, Upgrade, Runtime }
public enum DeploymentMode { Hosted, LocalValidation }

// Expected identities are authorization inputs, independent of the connection string.
public sealed record DeploymentAuthorization(string Endpoint, string Server, string Database,
    string Principal, string Stream, DeploymentOperation Operation, DeploymentMode Mode,
    string ReleaseHash, int Version = 16)
{
    public const string CuratedStream = "avklare-curated-v1";

    public void Validate()
    {
        if (new[] { Endpoint, Server, Database, Principal }.Any(string.IsNullOrWhiteSpace) ||
            Stream != CuratedStream || !Enum.IsDefined(Operation) || !Enum.IsDefined(Mode) ||
            string.IsNullOrWhiteSpace(ReleaseHash) || ReleaseHash.Length != 64 ||
            !ReleaseHash.All(Uri.IsHexDigit) || Version is not (14 or 15 or 16 or 17 or 18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30))
            throw new ArgumentException("Explicit deployment identity, stream, operation and release authorization are required.");
        if (Mode == DeploymentMode.LocalValidation &&
            (!Endpoint.Equals("ALGIEBA", StringComparison.OrdinalIgnoreCase) ||
             !Server.Equals("ALGIEBA", StringComparison.OrdinalIgnoreCase) ||
             Database is not ("AvklareRecon_DeploymentTest" or "AvklareRecon_IdentityTest")))
            throw new ArgumentException("Local validation requires an explicitly authorized deployment test target.");
    }
}

public sealed class DeploymentDatabase : ISqlConnectionFactory
{
    private readonly string _connectionString;
    public DeploymentAuthorization Authorization { get; }
    private readonly Func<SqlConnection, CancellationToken, Task>? _localPrincipal;

    public DeploymentDatabase(string connectionString, DeploymentAuthorization authorization)
        : this(connectionString, authorization, null) { }

    // Test assembly only: database-scoped WITHOUT LOGIN principals, no server login changes.
    internal DeploymentDatabase(string connectionString, DeploymentAuthorization authorization,
        Func<SqlConnection, CancellationToken, Task>? localPrincipal)
    {
        authorization.Validate();
        var cs = new SqlConnectionStringBuilder(connectionString);
        if (!cs.DataSource.Equals(authorization.Endpoint, StringComparison.OrdinalIgnoreCase) ||
            cs.InitialCatalog != authorization.Database || cs.AttachDBFilename.Length != 0 ||
            cs.FailoverPartner.Length != 0 || !cs.Encrypt.Equals(SqlConnectionEncryptOption.Mandatory) &&
            !cs.Encrypt.Equals(SqlConnectionEncryptOption.Strict) ||
            cs.TrustServerCertificate && authorization.Mode != DeploymentMode.LocalValidation ||
            authorization.Mode == DeploymentMode.LocalValidation &&
                (!cs.IntegratedSecurity || cs.UserID.Length != 0 || cs.Password.Length != 0) ||
            localPrincipal is not null && authorization.Mode != DeploymentMode.LocalValidation)
            throw new ArgumentException("Deployment SQL transport or configured target is not authorized.");
        cs.ConnectRetryCount = 0;
        cs.Enlist = false;
        if (localPrincipal is not null) cs.Pooling = false;
        _connectionString = cs.ConnectionString;
        Authorization = authorization;
        _localPrincipal = localPrincipal;
    }

    public Task<SqlConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        if (Authorization.Operation != DeploymentOperation.Runtime)
            throw new InvalidOperationException("Application stores require runtime operation authorization.");
        return OpenVerifiedAsync(cancellationToken);
    }

    public Task<SqlConnection> OpenMigrationAsync(CancellationToken cancellationToken = default)
    {
        if (Authorization.Operation == DeploymentOperation.Runtime)
            throw new InvalidOperationException("Runtime authorization cannot open a migration connection.");
        return OpenVerifiedAsync(cancellationToken);
    }

    private async Task<SqlConnection> OpenVerifiedAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            // Verify the physical target before the local test impersonation as well.
            await VerifyIdentityAsync(connection, false, cancellationToken);
            if (_localPrincipal is not null) await _localPrincipal(connection, cancellationToken);
            await VerifyIdentityAsync(connection, true, cancellationToken);
            if (Authorization.Operation == DeploymentOperation.Runtime)
            {
                await DeploymentSecurity.ValidateRuntimeAsync(connection, Authorization, cancellationToken);
                var matches = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.AvklareDeploymentRelease
                    WHERE Stream=@Stream AND Version=@Version AND ManifestHash=@ReleaseHash
                    """, Authorization, cancellationToken: cancellationToken));
                if (matches != 1) throw new InvalidOperationException("Deployment schema release is not authorized.");
            }
            else await DeploymentSecurity.RequireMigrationPermissionsAsync(connection, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task VerifyIdentityAsync(SqlConnection connection, bool principal, CancellationToken token)
    {
        var identity = await connection.QuerySingleAsync<Identity>(new CommandDefinition("""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) ServerName, DB_NAME() DatabaseName,
                USER_NAME() PrincipalName, CONVERT(int,IS_ROLEMEMBER('db_owner')) OwnerMember,
                CONVERT(int,IS_ROLEMEMBER('db_ddladmin')) DdlMember,
                CONVERT(int,IS_ROLEMEMBER('db_securityadmin')) SecurityMember,
                CONVERT(int,HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL')) HasControl
            """, cancellationToken: token));
        if (!identity.ServerName.Equals(Authorization.Server, StringComparison.OrdinalIgnoreCase) ||
            identity.DatabaseName != Authorization.Database || principal && identity.PrincipalName != Authorization.Principal)
            throw new InvalidOperationException("SQL Server reported an unauthorized deployment identity.");
        if (principal && Authorization.Operation == DeploymentOperation.Runtime &&
            (identity.PrincipalName == "dbo" || identity.OwnerMember != 0 || identity.DdlMember != 0 ||
             identity.SecurityMember != 0 || identity.HasControl != 0))
            throw new InvalidOperationException("Deployment runtime must use a restricted SQL principal.");
    }

    private sealed record Identity(string ServerName, string DatabaseName, string PrincipalName,
        int? OwnerMember, int? DdlMember, int? SecurityMember, int? HasControl);
}
