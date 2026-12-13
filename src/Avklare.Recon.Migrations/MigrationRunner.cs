using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Avklare.Recon.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Migrations;

public sealed record DeploymentMigrationResult(int Version, string ReleaseHash, IReadOnlyList<string> Executed);

public sealed class MigrationRunner(DeploymentDatabase database)
{
    public Task<DeploymentMigrationResult> RunAsync(CancellationToken token = default) => RunAsync(new(), null, token);

    internal async Task<DeploymentMigrationResult> RunAsync(MigrationManifest manifest,
        Func<int, Task>? afterScript, CancellationToken token = default)
    {
        var auth = database.Authorization;
        if (auth.Operation == DeploymentOperation.Runtime || auth.ReleaseHash != manifest.ReleaseHash(auth.Version))
            throw new InvalidOperationException("Migration operation or release is not explicitly authorized.");
        if (manifest.ReleaseHash(15) != DeploymentSecurity.V15ReleaseHash)
            throw new InvalidOperationException("The published v15 release fingerprint changed.");
        if (manifest.ReleaseHash(16) != DeploymentSecurity.V16ReleaseHash)
            throw new InvalidOperationException("The published v16 release fingerprint changed.");
        if (manifest.ReleaseHash(17) != DeploymentSecurity.V17ReleaseHash)
            throw new InvalidOperationException("The published v17 release fingerprint changed.");
        await using var connection = await database.OpenMigrationAsync(token);
        // One session owns the deployment lock across preflight, transaction and final receipt.
        var locked = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource='AvklareDeploymentMigration',@LockMode='Exclusive',
                @LockOwner='Session',@LockTimeout=30000;
            SELECT @result;
            """, cancellationToken: token));
        if (locked < 0) throw new InvalidOperationException("Cannot serialize deployment migrations.");
        try
        {
            await SetContextAsync(connection, auth, token);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            try
            {
                var prior = await PreflightAsync(connection, transaction, manifest, auth, token);
                var original = prior==0 ? null : await connection.QuerySingleAsync<Release>(new CommandDefinition(
                    "SELECT Stream,Version,ManifestHash,CatalogHash FROM dbo.AvklareDeploymentRelease",transaction:transaction,cancellationToken:token));
                Release? v15Boundary = original?.Version==15 ? original : null;
                Release? v17Boundary = original?.Version==17 ? original : null;
                Release? v19Boundary = original?.Version==19 ? original : null;
                Release? v28Boundary = original?.Version==28 ? original : null;
                Release? v29Boundary = original?.Version==29 ? original : null;
                Release? v27Boundary = original?.Version==27 ? original : null;
                Release? v26Boundary = original?.Version==26 ? original : null;
                Release? v25Boundary = original?.Version==25 ? original : null;
                Release? v24Boundary = original?.Version==24 ? original : null;
                Release? v23Boundary = original?.Version==23 ? original : null;
                Release? v22Boundary = original?.Version==22 ? original : null;
                Release? v21Boundary = original?.Version==21 ? original : null;
                Release? v20Boundary = original?.Version==20 ? original : null;
                var originalHistoryVersions = original?.Version>=16
                    ? (await connection.QueryAsync<int>(new CommandDefinition("SELECT Version FROM dbo.AvklareDeploymentSecurityHistory",transaction:transaction,cancellationToken:token))).ToHashSet()
                    : new HashSet<int>();
                var executed = new List<string>();
                foreach (var resource in manifest.Resources.Skip(prior).Take(manifest.ScriptCount(auth.Version) - prior))
                {
                    if (resource.Ordinal == 33)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,29,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,29,transaction,token);
                        v29Boundary = new(auth.Stream,29,manifest.ReleaseHash(29),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal == 32)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,28,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,28,transaction,token);
                        v28Boundary = new(auth.Stream,28,manifest.ReleaseHash(28),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal == 31)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,27,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,27,transaction,token);
                        v27Boundary=new(auth.Stream,27,manifest.ReleaseHash(27),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal == 30)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,26,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,26,transaction,token);
                        v26Boundary=new(auth.Stream,26,manifest.ReleaseHash(26),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal == 29)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,25,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,25,transaction,token);
                        v25Boundary=new(auth.Stream,25,manifest.ReleaseHash(25),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal == 28)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,24,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,24,transaction,token);
                        v24Boundary=new(auth.Stream,24,manifest.ReleaseHash(24),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==27)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,23,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,23,transaction,token);
                        v23Boundary=new(auth.Stream,23,manifest.ReleaseHash(23),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==26)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,22,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,22,transaction,token);
                        v22Boundary=new(auth.Stream,22,manifest.ReleaseHash(22),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==25)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,21,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,21,transaction,token);
                        v21Boundary=new(auth.Stream,21,manifest.ReleaseHash(21),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==24)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,20,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,20,transaction,token);
                        v20Boundary=new(auth.Stream,20,manifest.ReleaseHash(20),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==23)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,19,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,19,transaction,token);
                        v19Boundary=new(auth.Stream,19,manifest.ReleaseHash(19),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if(resource.Ordinal==20)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,17,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,17,transaction,token);
                        v17Boundary=new(auth.Stream,17,manifest.ReleaseHash(17),(await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash);
                    }
                    if (resource.Ordinal==17)
                    {
                        await DeploymentSecurity.ValidateManagedAsync(connection,15,transaction,token);
                        await ApplicationSourceContract.ValidateAsync(connection,manifest,15,transaction,token);
                        v15Boundary = new(auth.Stream,15,manifest.ReleaseHash(15),(await SchemaCatalog.ReadAsync(connection,transaction,token)).Hash);
                    }
                    var bytes = manifest.Bytes(resource);
                    // GO is a client batch separator, not a SQL statement. No script substitution or rewriting.
                    var sql = new UTF8Encoding(false, true).GetString(bytes);
                    foreach (var batch in Regex.Split(sql, @"^\s*GO\s*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                        if (!string.IsNullOrWhiteSpace(batch))
                            await connection.ExecuteAsync(new CommandDefinition(batch, transaction: transaction,
                                commandTimeout: 120, cancellationToken: token));
                    await connection.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.AvklareDeploymentJournal(ScriptName,Ordinal,Sha256) VALUES(@Name,@Ordinal,@Sha256)
                        """, new { resource.Name, resource.Ordinal, Sha256 = System.Security.Cryptography.SHA256.HashData(bytes) },
                        transaction, cancellationToken: token));
                    executed.Add(resource.Name);
                    if (afterScript is not null) await afterScript(resource.Ordinal);
                }
                await DeploymentSecurity.ValidateManagedAsync(connection,auth.Version,transaction,token);
                await ApplicationSourceContract.ValidateAsync(connection,manifest,auth.Version,transaction,token);
                var catalog = auth.Version>=16 ? await SchemaCatalog.ReadApplicationAsync(connection,transaction,token) :
                    await SchemaCatalog.ReadAsync(connection, transaction, token);
                if (executed.Count == 0)
                {
                    await transaction.CommitAsync(token);
                    return new(auth.Version, auth.ReleaseHash, executed.AsReadOnly());
                }
                if (auth.Version>=16)
                {
                    if ((v15Boundary?.CatalogHash ?? original?.CatalogHash)!=catalog.Hash)
                        throw new InvalidOperationException("v16 changed the independently verified v15 financial application state.");
                    var history = new Dictionary<int,Release> { [auth.Version]=new(auth.Stream,auth.Version,auth.ReleaseHash,catalog.Hash) };
                    if (v15Boundary is not null) history[15]=v15Boundary;
                    if (auth.Version>=17 && !originalHistoryVersions.Contains(16)) history[16]=new(auth.Stream,16,manifest.ReleaseHash(16),catalog.Hash);
                    if(auth.Version>=18 && !originalHistoryVersions.Contains(17))
                        history[17]=v17Boundary ?? throw new InvalidOperationException("Missing independently verified v17 boundary.");
                    if(auth.Version>=19 && !originalHistoryVersions.Contains(18) && original is {Version:18}) history[18]=original;
                    if(auth.Version>=20 && !originalHistoryVersions.Contains(19)) history[19]=v19Boundary ?? throw new InvalidOperationException("Missing independently verified v19 boundary.");
                    if(auth.Version>=21 && !originalHistoryVersions.Contains(20)) history[20]=v20Boundary ?? throw new InvalidOperationException("Missing independently verified v20 boundary.");
                    if(auth.Version>=22 && !originalHistoryVersions.Contains(21)) history[21]=v21Boundary ?? throw new InvalidOperationException("Missing independently verified v21 boundary.");
                    if(auth.Version>=23 && !originalHistoryVersions.Contains(22)) history[22]=v22Boundary ?? throw new InvalidOperationException("Missing independently verified v22 boundary.");
                    if(auth.Version>=24 && !originalHistoryVersions.Contains(23)) history[23]=v23Boundary ?? throw new InvalidOperationException("Missing independently verified v23 boundary.");
                    if (auth.Version>=25 && !originalHistoryVersions.Contains(24))
                        history[24]=v24Boundary ?? throw new InvalidOperationException("Missing independently verified v24 boundary.");
                    if(auth.Version>=26 && !originalHistoryVersions.Contains(25))
                        history[25]=v25Boundary ?? throw new InvalidOperationException("Missing independently verified v25 boundary.");
                    if(auth.Version>=27 && !originalHistoryVersions.Contains(26))
                        history[26]=v26Boundary ?? throw new InvalidOperationException("Missing independently verified v26 boundary.");
                    if(auth.Version>=28 && !originalHistoryVersions.Contains(27))
                        history[27]=v27Boundary ?? throw new InvalidOperationException("Missing independently verified v27 boundary.");
                    if (auth.Version>=29 && !originalHistoryVersions.Contains(28))
                        history[28]=v28Boundary ?? throw new InvalidOperationException("Missing independently verified v28 boundary.");
                    if (auth.Version>=30 && !originalHistoryVersions.Contains(29))
                        history[29]=v29Boundary ?? throw new InvalidOperationException("Missing independently verified v29 boundary.");
                    if (original is { Version:14 }) history.Add(14,original);
                    foreach (var release in history.Values.OrderBy(r=>r.Version))
                    {
                        if (originalHistoryVersions.Contains(release.Version)) continue;
                        await connection.ExecuteAsync(new CommandDefinition("""
                            INSERT dbo.AvklareDeploymentSecurityHistory(Version,ManifestHash,CatalogHash,ContractHash)
                            VALUES(@Version,@ManifestHash,@CatalogHash,@ContractHash)
                            """,new { release.Version,release.ManifestHash,release.CatalogHash,
                                ContractHash=DeploymentSecurity.ContractHash(release.Version) },transaction,cancellationToken:token));
                    }
                }
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AvklareDeploymentRelease SET Version=@Version,ManifestHash=@ReleaseHash,CatalogHash=@CatalogHash WHERE Stream=@Stream;
                    IF @@ROWCOUNT=0 INSERT dbo.AvklareDeploymentRelease(Stream,Version,ManifestHash,CatalogHash)
                        VALUES(@Stream,@Version,@ReleaseHash,@CatalogHash);
                    """, new { auth.Stream, auth.Version, auth.ReleaseHash, CatalogHash = catalog.Hash },
                    transaction, cancellationToken: token));
                await transaction.CommitAsync(token);
                return new(auth.Version, auth.ReleaseHash, executed.AsReadOnly());
            }
            catch
            {
                if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition("EXEC sys.sp_releaseapplock @Resource='AvklareDeploymentMigration',@LockOwner='Session'"));
        }
    }

    private static async Task<int> PreflightAsync(SqlConnection connection, SqlTransaction transaction,
        MigrationManifest manifest, DeploymentAuthorization auth, CancellationToken token)
    {
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped=0
                AND SCHEMA_NAME(schema_id) NOT IN ('capture','statement','verification','binding','identity','portfolio','opening','managed')
                AND object_id NOT IN (ISNULL(OBJECT_ID('dbo.AvklareDeploymentJournal'),0),ISNULL(OBJECT_ID('dbo.AvklareDeploymentRelease'),0),ISNULL(OBJECT_ID('dbo.AvklareDeploymentSecurityHistory'),0))
                AND (parent_object_id=0 OR parent_object_id NOT IN (ISNULL(OBJECT_ID('dbo.AvklareDeploymentJournal'),0),ISNULL(OBJECT_ID('dbo.AvklareDeploymentRelease'),0),ISNULL(OBJECT_ID('dbo.AvklareDeploymentSecurityHistory'),0))))
                + (SELECT COUNT(*) FROM sys.schemas WHERE name NOT IN
                    ('capture','statement','verification','binding','identity','portfolio','opening','managed','dbo','guest','INFORMATION_SCHEMA','sys',
                     'db_owner','db_accessadmin','db_securityadmin','db_ddladmin','db_backupoperator',
                     'db_datareader','db_datawriter','db_denydatareader','db_denydatawriter'))
            """, transaction: transaction, cancellationToken: token)) != 0)
            throw new InvalidOperationException("Unknown objects in the dedicated deployment database.");
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo')
                AND name IN ('AvklareDeploymentJournal','AvklareDeploymentRelease')
            """, transaction: transaction, cancellationToken: token));
        if (exists == 0)
        {
            if (auth.Operation != DeploymentOperation.Initialize || await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped=0) +
                    (SELECT COUNT(*) FROM sys.schemas WHERE name IN ('capture','statement','verification','binding','identity','portfolio','opening','managed'))
                """, transaction: transaction, cancellationToken: token)) != 0)
                throw new InvalidOperationException("Initialization requires an explicitly authorized empty database.");
            return 0;
        }
        if (exists != 2 || auth.Operation != DeploymentOperation.Upgrade)
            throw new InvalidOperationException("Unknown/partial database or initialization of an existing deployment.");
        var releases = (await connection.QueryAsync<Release>(new CommandDefinition(
            "SELECT Stream,Version,ManifestHash,CatalogHash FROM dbo.AvklareDeploymentRelease", transaction: transaction,
            cancellationToken: token))).ToArray();
        if (releases.Length != 1 || releases[0].Stream != auth.Stream || releases[0].Version > auth.Version ||
            releases[0].ManifestHash != manifest.ReleaseHash(releases[0].Version))
            throw new InvalidOperationException("Unknown deployment release or attempted downgrade.");
        await DeploymentSecurity.ValidateManagedAsync(connection,releases[0].Version,transaction,token);
        await ApplicationSourceContract.ValidateAsync(connection,manifest,releases[0].Version,transaction,token);
        var rows = (await connection.QueryAsync<Receipt>(new CommandDefinition(
            "SELECT ScriptName,Ordinal,Sha256 FROM dbo.AvklareDeploymentJournal ORDER BY Ordinal",
            transaction: transaction, cancellationToken: token))).ToArray();
        var count = manifest.ScriptCount(releases[0].Version);
        if (rows.Length != count || rows.Where((r, i) => r.Ordinal != i || r.ScriptName != manifest.Resources[i].Name ||
                Convert.ToHexString(r.Sha256) != manifest.Resources[i].Sha256Lf &&
                Convert.ToHexString(r.Sha256) != manifest.Resources[i].Sha256CrLf).Any() ||
            (releases[0].Version>=16 ? await SchemaCatalog.ReadApplicationAsync(connection,transaction,token) :
                await SchemaCatalog.ReadAsync(connection, transaction, token)).Hash != releases[0].CatalogHash)
            throw new InvalidOperationException("Deployment journal or schema differs from its recorded release.");
        if (releases[0].Version>=16)
        {
            var history=(await connection.QueryAsync<SecurityHistory>(new CommandDefinition(
                "SELECT Version,ManifestHash,CatalogHash,ContractHash FROM dbo.AvklareDeploymentSecurityHistory",transaction:transaction,cancellationToken:token))).ToArray();
            if (history.Length<2 || history.Length>releases[0].Version-13 || !history.Any(r=>r.Version==15) || !history.Any(r=>r.Version==16) ||
                releases[0].Version>=18 && !history.Any(r=>r.Version==17) ||
                !history.Any(r=>r.Version==releases[0].Version) ||
                history.Any(r=>r.Version<14 || r.Version>releases[0].Version || r.ManifestHash!=manifest.ReleaseHash(r.Version) ||
                    r.ContractHash!=DeploymentSecurity.ContractHash(r.Version) || r.CatalogHash.Length!=64 ||
                    (r.Version>=15 && r.CatalogHash!=releases[0].CatalogHash)))
                throw new InvalidOperationException("Deployment security history differs from explicit release contracts.");
        }
        return count;
    }

    private static async Task SetContextAsync(SqlConnection connection, DeploymentAuthorization auth, CancellationToken token)
    {
        foreach (var (key, value) in new[] { ("Stream", auth.Stream), ("Operation", auth.Operation.ToString()),
                     ("Server", auth.Server), ("Database", auth.Database), ("Principal", auth.Principal) })
            await connection.ExecuteAsync(new CommandDefinition(
                "EXEC sys.sp_set_session_context @key=@Key,@value=@Value,@read_only=1",
                new { Key = "AvklareDeployment" + key, Value = value }, cancellationToken: token));
    }

    private sealed record Release(string Stream, int Version, string ManifestHash, string CatalogHash);
    private sealed record Receipt(string ScriptName, int Ordinal, byte[] Sha256);
    private sealed record SecurityHistory(int Version,string ManifestHash,string CatalogHash,string ContractHash);
}
