using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public sealed record DeploymentSecurityInventory(string ContractHash, string[] Permissions,
    string[] ManagedRoles, string[] OperatorMemberships);

// Expectations come from reviewed source contracts, never from the target being validated.
public static class DeploymentSecurity
{
    public const string DiagnosticRole = "AvklareDiagnosticRuntime";
    public const string V15ReleaseHash = "02B4E212D0B38E1DF5AEFA614260FFAD2BCCAB8C96CD949AB08C86AEFC16A2C5";
    public const string V16ReleaseHash = "DC1B7CC3E4BE1EBDDA37FA4920DCF8E82F5F8DED4DFCD19D3C1522A4948419BC";
    public const string V17ReleaseHash = "7A348E4CD8D02BEDA64AD3DFCD22D556ACF9BB3BEFC03570DB86FEB80396F69B";
    // Independently retained c7e418a validation/catalog receipt, not a hash learned from this connection.
    public const string ReviewedV15ApplicationHash = "3DFF5CBCE9B5FB9259A33AB6A0285B3B29AD6EA19045CBD87FBE73DE6D504AA0";
    private static readonly string[] LegacyRoles = ["AvklareBindingRuntime", "AvklareCaptureRuntime", "AvklareStatementRuntime", "AvklareVerificationRuntime"];
    private static readonly string[] FinancialSchemas = ["binding", "capture", "statement", "verification"];
    private static readonly string[] ControlNames = ["AvklareDeploymentJournal", "AvklareDeploymentRelease", "AvklareDeploymentSecurityHistory"];
    private static readonly string[] Procedures = ["capture.StartRun", "capture.AppendPage", "capture.PostRecord",
        "capture.FinalizeRun", "capture.FailRun", "capture.SaveReconciliation", "verification.Publish",
        "verification.ReadPublication", "binding.ReadCapture", "binding.Publish", "binding.PublishCaptureDiagnostic"];
    private static readonly string[] Types = ["capture.RecordKeys", "capture.Intervals", "capture.Movements",
        "capture.BalanceObservations", "verification.PayloadInput"];
    // SQL Server 2022+ exposes these read-only permissions implied by VIEW DEFINITION.
    private static readonly string[] MetadataPermissions = ["VIEW DEFINITION", "VIEW SECURITY DEFINITION", "VIEW PERFORMANCE DEFINITION"];

    public static string[] ExpectedPermissions(int version)
    {
        using var stream = typeof(DeploymentSecurity).Assembly.GetManifestResourceStream(
            $"Avklare.Recon.Data.Security.v{(version >= 16 ? 16 : 15)}-permissions.json")!;
        var rows = JsonSerializer.Deserialize<string[]>(stream)!;
        return rows.Where(r => version >= 15 || !r.Contains("|dbo.AvklareDeployment", StringComparison.Ordinal))
            .Concat(version>=17 ? ["AvklareIdentityRuntime|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease||SELECT|GRANT|dbo"] : Array.Empty<string>()).Concat(version>=19 ? ["AvklarePortfolioRuntime|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease||SELECT|GRANT|dbo"] : Array.Empty<string>()).Concat(version>=22 ? new[]{"AvklareOpeningRuntime","AvklareOpeningWorker"}.Select(r=>r+"|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease||SELECT|GRANT|dbo") : Array.Empty<string>()).Concat(version>=25 ? ["AvklareManagedRuntime|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease||SELECT|GRANT|dbo"] : Array.Empty<string>())
            .Concat(version >= WebRuntimeSecurity.Release ? [WebRuntimeSecurity.ReleasePermission] : Array.Empty<string>())
            .Order(StringComparer.Ordinal).ToArray();
    }

    public static string ContractHash(int version) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"deployment-security-v1:{version}\n" + string.Join('\n', ExpectedPermissions(version)) + "\n" +
        string.Join('\n', ControlNames.Take(version >= 16 ? 3 : 2).SelectMany(n => ExpectedColumns(n))) +
        "\ncontrols:dbo-owned;pk-clustered;ordinal-unique-nonclustered;utc-default;no-extra-checks-fks-triggers;managed-roles:dbo-owned,no-nesting" +
        (version>=17 ? "\nidentity-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(IdentitySecurity.Source))) : "")+
        (version>=18 ? "\nidentity-correction:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(IdentitySecurity.CorrectionSource))) : "")+
        (version>=19 ? "\nportfolio-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PortfolioSecurity.Source))) : "")+
        (version>=20 ? "\nportfolio-correction:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PortfolioSecurity.CorrectionSource))) : "")+
        (version>=21 ? "\nportfolio-shape:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PortfolioSecurity.ShapeSource))) : "")+
        (version>=22 ? "\nopening-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OpeningSecurity.Source))) : "")+
        (version>=23 ? "\nopening-probe-correction:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OpeningSecurity.CorrectionSource))) : "") +
        (version>=24 ? "\nopening-publication:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OpeningSecurity.PublicationSource))) : "") +
        (version>=25 ? "\nmanaged-wallet-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedWalletSecurity.Source))) : "") +
        (version>=26 ? "\nmanaged-retirement-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedWalletSecurity.RetirementSource))) : "") +
        (version>=27 ? "\nmanaged-live-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedWalletSecurity.LiveSource))) : "") +
        (version>=28 ? "\nmanaged-scoped-claim-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedWalletSecurity.ScopedClaimSource))) : "") +
        (version>=30 ? "\nmanaged-guided-demo-source:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ManagedWalletSecurity.GuidedDemoSource))) : ""))));

    public static async Task RequireVisibilityAsync(SqlConnection connection, SqlTransaction? transaction = null,
        CancellationToken token = default)
    {
        var visible = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')", transaction: transaction, cancellationToken: token));
        if (visible != 1) throw new InvalidOperationException("Complete database catalog visibility is required; hidden or ambiguous metadata is rejected.");
    }

    public static async Task RequireMigrationPermissionsAsync(SqlConnection connection, CancellationToken token)
    {
        await RequireVisibilityAsync(connection, token: token);
        // Conservative current migration contract: database-scoped control, never server administration.
        // CONTROL without effective VIEW DEFINITION is insufficient (an explicit DENY can restrict visibility).
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM (VALUES(N'CONTROL'),(N'VIEW DEFINITION'),(N'CREATE SCHEMA'),(N'CREATE TABLE'),
                    (N'CREATE PROCEDURE'),(N'CREATE FUNCTION'),(N'CREATE TYPE'),(N'CREATE ROLE'),
                    (N'ALTER ANY ROLE'),(N'ALTER ANY USER')) required(PermissionName)
                WHERE ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE',PermissionName),0)<>1
                """, cancellationToken: token)) != 0)
            throw new InvalidOperationException("The migration principal lacks the required database-scoped DDL, grant and role administration authority.");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM (VALUES(N'dbo'),(N'capture'),(N'statement'),(N'verification'),(N'binding'),(N'identity')) required(Name)
                WHERE SCHEMA_ID(Name) IS NOT NULL AND (ISNULL(HAS_PERMS_BY_NAME(Name,'SCHEMA','CONTROL'),0)<>1
                    OR ISNULL(HAS_PERMS_BY_NAME(Name,'SCHEMA','ALTER'),0)<>1)
                """,cancellationToken:token))!=0)
            throw new InvalidOperationException("Migration schema authority is denied or ambiguous.");
    }

    public static async Task<DeploymentSecurityInventory> ValidateManagedAsync(SqlConnection connection, int version,
        SqlTransaction? transaction = null, CancellationToken token = default)
    {
        await RequireVisibilityAsync(connection, transaction, token);
        var roles = LegacyRoles.Concat(version >= 16 ? [DiagnosticRole] : Array.Empty<string>()).Order(StringComparer.Ordinal).ToArray();
        var owners = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(name,'|',USER_NAME(owning_principal_id)) FROM sys.database_principals
            WHERE name IN @roles AND type='R' AND is_fixed_role=0 ORDER BY name
            """, new { roles }, transaction, cancellationToken: token))).ToArray();
        Equal(roles.Select(r => r + "|dbo"), owners, "Managed role definitions/ownership");
        var graph = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(parent.name,'|',member.name) FROM sys.database_role_members e
            JOIN sys.database_principals parent ON parent.principal_id=e.role_principal_id
            JOIN sys.database_principals member ON member.principal_id=e.member_principal_id
            WHERE member.name IN @roles OR (parent.name IN @roles AND member.type='R')
            """, new { roles }, transaction, cancellationToken: token))).ToArray();
        if (graph.Length != 0) throw new InvalidOperationException("Managed runtime roles cannot participate in role nesting.");
        var schemaOwners = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(name,'|',USER_NAME(principal_id)) FROM sys.schemas WHERE name IN @schemas
            """, new { schemas = FinancialSchemas }, transaction, cancellationToken: token))).ToArray();
        Equal(FinancialSchemas.Select(s => s + "|dbo"), schemaOwners, "Application schema ownership");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
            WHERE s.name IN @schemas AND COALESCE(o.principal_id,s.principal_id)<>USER_ID('dbo')
            """, new { schemas = FinancialSchemas }, transaction, cancellationToken: token)) != 0)
            throw new InvalidOperationException("Application objects have unexpected ownership.");

        foreach (var name in ControlNames.Take(version >= 16 ? 3 : 2))
            await ValidateControlAsync(connection, transaction, name, token);
        if (version < 16 && await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT OBJECT_ID('dbo.AvklareDeploymentSecurityHistory')", transaction: transaction, cancellationToken: token)) is not null)
            throw new InvalidOperationException("Unexpected security history on a legacy release.");

        var permissions = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(grantee.name COLLATE DATABASE_DEFAULT,'|',p.class_desc COLLATE DATABASE_DEFAULT,'|',(CASE p.class WHEN 0 THEN ''
                WHEN 1 THEN CONCAT(OBJECT_SCHEMA_NAME(p.major_id),'.',OBJECT_NAME(p.major_id))
                WHEN 3 THEN SCHEMA_NAME(p.major_id) WHEN 4 THEN USER_NAME(p.major_id)
                WHEN 6 THEN CONCAT(SCHEMA_NAME(ty.schema_id),'.',ty.name COLLATE DATABASE_DEFAULT) ELSE CONCAT('class:',p.class,':',p.major_id) END) COLLATE DATABASE_DEFAULT,
                '|',CASE WHEN p.class=1 AND p.minor_id>0 THEN COL_NAME(p.major_id,p.minor_id) ELSE '' END,
                '|',p.permission_name COLLATE DATABASE_DEFAULT,'|',p.state_desc COLLATE DATABASE_DEFAULT,'|',grantor.name COLLATE DATABASE_DEFAULT)
            FROM sys.database_permissions p
            JOIN sys.database_principals grantee ON grantee.principal_id=p.grantee_principal_id
            JOIN sys.database_principals grantor ON grantor.principal_id=p.grantor_principal_id
            LEFT JOIN sys.types ty ON p.class=6 AND ty.user_type_id=p.major_id
            WHERE grantee.name IN @roles OR
                (p.class=1 AND (OBJECT_SCHEMA_NAME(p.major_id) IN @schemas OR
                    (OBJECT_SCHEMA_NAME(p.major_id)='dbo' AND OBJECT_NAME(p.major_id) IN @controls))) OR
                (p.class=3 AND SCHEMA_NAME(p.major_id) IN @schemas) OR
                (p.class=6 AND SCHEMA_NAME(ty.schema_id) IN @schemas) OR
                (p.class=4 AND USER_NAME(p.major_id) IN @roles) OR
                (p.class=0 AND grantee.name='public' AND NOT (p.state='G' AND p.permission_name IN
                    ('CONNECT','VIEW ANY COLUMN ENCRYPTION KEY DEFINITION','VIEW ANY COLUMN MASTER KEY DEFINITION')))
            """, new { roles, schemas = FinancialSchemas, controls = ControlNames }, transaction, cancellationToken: token))).ToArray();
        Equal(ExpectedPermissions(version), permissions, "Deployment-managed permissions");
        if (version >= WebRuntimeSecurity.Release)
            await WebRuntimeSecurity.ValidateRoleAsync(connection, transaction, token);
        if (version>=17) await IdentitySecurity.ValidateSchemaAsync(connection,transaction,token,
            includeRoleData:await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME('identity.AspNetRoles','OBJECT','SELECT')",transaction:transaction,cancellationToken:token))==1,version:version);
        else if (await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT SCHEMA_ID('identity')",transaction:transaction,cancellationToken:token)) is not null)
            throw new InvalidOperationException("Identity schema is not part of a legacy deployment release.");
        if(version>=22) await OpeningSecurity.ValidateSchemaAsync(connection,transaction,token,version:version);
        if(version>=19) await PortfolioSecurity.ValidateSchemaAsync(connection,transaction,token,version:version);
        if (version>=25) await ManagedWalletSecurity.ValidateSchemaAsync(connection,transaction,token,version);
        else if (await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT SCHEMA_ID('managed')",transaction:transaction,cancellationToken:token)) is not null)
            throw new InvalidOperationException("Managed wallet schema is not part of this release.");
        if (version>=16)
        {
            // Operator-provisioned users are not an immutable list. Each declared diagnostic
            // member must satisfy the same provisioning policy; unrelated users/roles are excluded.
            var invalidOperators = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM sys.database_role_members declaration
                JOIN sys.database_principals u ON u.principal_id=declaration.member_principal_id
                WHERE declaration.role_principal_id=USER_ID(@role) AND (
                    u.type NOT IN ('S','U','G','E','X') OR
                    EXISTS(SELECT 1 FROM sys.database_role_members e WHERE e.member_principal_id=u.principal_id AND e.role_principal_id<>USER_ID(@role)) OR
                    EXISTS(SELECT 1 FROM sys.database_permissions p WHERE p.grantee_principal_id=u.principal_id
                        AND NOT(p.class=0 AND p.state='G' AND p.permission_name='CONNECT')) OR
                    EXISTS(SELECT 1 FROM sys.schemas s WHERE s.principal_id=u.principal_id) OR
                    EXISTS(SELECT 1 FROM sys.objects o WHERE o.principal_id=u.principal_id) OR
                    EXISTS(SELECT 1 FROM sys.database_principals p WHERE p.owning_principal_id=u.principal_id))
                """,new { role=DiagnosticRole },transaction,cancellationToken:token));
            if (invalidOperators!=0) throw new InvalidOperationException("Operator-provisioned diagnostic membership/permissions violate the runtime contract.");
        }
        var operators = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(parent.name COLLATE DATABASE_DEFAULT,'|',member.name COLLATE DATABASE_DEFAULT,'|',member.type_desc COLLATE DATABASE_DEFAULT) FROM sys.database_role_members e
            JOIN sys.database_principals parent ON parent.principal_id=e.role_principal_id
            JOIN sys.database_principals member ON member.principal_id=e.member_principal_id
            WHERE parent.name IN @roles ORDER BY parent.name,member.name
            """, new { roles }, transaction, cancellationToken: token))).ToArray();
        return new(ContractHash(version), permissions.Order(StringComparer.Ordinal).ToArray(), owners, operators);
    }

    public static async Task ValidateRuntimeAsync(SqlConnection connection, DeploymentAuthorization auth, CancellationToken token)
    {
        if (auth.Version is not (16 or 17 or 18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30)) throw new InvalidOperationException("Diagnostic runtime requires a reviewed security boundary.");
        await RequireVisibilityAsync(connection, token: token);
        var tokenRoles = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sys.user_token WHERE type IN ('ROLE','DATABASE ROLE','APPLICATION ROLE')", cancellationToken: token))).ToArray();
        Equal(new[] { "public", DiagnosticRole }, tokenRoles, "Effective runtime role membership");
        var unexpectedToken = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY'
                AND name NOT IN (@principal,'public',@role)
            """, new { principal = auth.Principal, role = DiagnosticRole }, cancellationToken: token));
        if (unexpectedToken != 0) throw new InvalidOperationException("Unapproved inherited runtime security token.");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN (SELECT principal_id FROM sys.user_token))+
                (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN (SELECT principal_id FROM sys.user_token))+
                (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN (SELECT principal_id FROM sys.user_token))
            """, cancellationToken: token)) != 0)
            throw new InvalidOperationException("Runtime token must not own schemas, objects or principals.");
        var databasePermissions = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')", cancellationToken: token))).ToArray();
        var allowedDatabase = MetadataPermissions.Concat(["CONNECT", "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION", "VIEW ANY COLUMN MASTER KEY DEFINITION"]);
        if (!databasePermissions.Contains("CONNECT") || !databasePermissions.Contains("VIEW DEFINITION") ||
            databasePermissions.Except(allowedDatabase,StringComparer.Ordinal).Any())
            throw new InvalidOperationException("Unapproved effective database permissions.");
        await ValidateManagedAsync(connection, auth.Version, token: token);
        // VIEW DEFINITION makes all user objects visible. Evaluate object AND column permissions;
        // column exceptions can override an object-level DENY in SQL Server.
        var objects = (await connection.QueryAsync<ObjectIdentity>(new CommandDefinition("""
            SELECT CONCAT(QUOTENAME(s.name),'.',QUOTENAME(o.name)) Name,s.name SchemaName,o.name ObjectName,RTRIM(o.type) Type
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
            WHERE o.is_ms_shipped=0 AND o.type IN ('U','P','FN','IF','TF','V')
            """, cancellationToken: token))).ToArray();
        foreach (var obj in objects)
        {
            var allowed = MetadataPermissions.ToHashSet(StringComparer.Ordinal);
            if (obj.SchemaName == "capture" && obj.Type == "U" || obj.SchemaName == "dbo" &&
                obj.ObjectName is "AvklareDeploymentRelease" or "AvklareDeploymentSecurityHistory") allowed.Add("SELECT");
            if (Procedures.Contains(obj.SchemaName + "." + obj.ObjectName)) allowed.Add("EXECUTE");
            var effective = (await connection.QueryAsync<EffectivePermission>(new CommandDefinition(
                "SELECT permission_name PermissionName,subentity_name Subentity FROM sys.fn_my_permissions(@name,'OBJECT')",
                new { name = obj.Name }, cancellationToken: token))).ToArray();
            if (effective.Any(p => !allowed.Contains(p.PermissionName)))
                throw new InvalidOperationException("Unapproved effective object or column permission: " + obj.Name);
            foreach (var required in allowed.Where(p => !MetadataPermissions.Contains(p)))
                if (await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
                    "SELECT HAS_PERMS_BY_NAME(@name,'OBJECT',@permission)", new { name = obj.Name, permission = required }, cancellationToken: token)) != 1)
                    throw new InvalidOperationException("Required runtime operation is missing or ambiguous.");
        }
        foreach (var type in Types)
        {
            var effective = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT permission_name FROM sys.fn_my_permissions(@name,'TYPE')",new { name=type },cancellationToken:token))).ToArray();
            if (!effective.Contains("EXECUTE") || !effective.Contains("REFERENCES") ||
                effective.Except(MetadataPermissions.Concat(["EXECUTE", "REFERENCES"]),StringComparer.Ordinal).Any())
                throw new InvalidOperationException("Runtime table-valued type permission mismatch.");
        }
        // Role/database grants cannot be the only path to schema-level DDL or ownership.
        var schemas = await connection.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.schemas",cancellationToken:token));
        foreach (var schema in schemas)
        {
            var effective = await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT permission_name FROM sys.fn_my_permissions(@name,'SCHEMA')",new { name=schema },cancellationToken:token));
            var allowed = schema == "capture" ? MetadataPermissions.Concat(["SELECT"]) : MetadataPermissions;
            if (effective.Except(allowed,StringComparer.Ordinal).Any()) throw new InvalidOperationException("Unapproved schema permissions.");
        }
        var history=(await connection.QueryAsync<HistoryRow>(new CommandDefinition(
            "SELECT Version,ManifestHash,CatalogHash,ContractHash FROM dbo.AvklareDeploymentSecurityHistory",cancellationToken:token))).ToArray();
        var current=history.SingleOrDefault(r=>r.Version==auth.Version);
        var legacy=history.SingleOrDefault(r=>r.Version==15);
        if (history.Length <2 || history.Length>auth.Version-13 || history.Any(r=>r.Version<14 || r.Version>auth.Version ||
                r.ContractHash!=ContractHash(r.Version) || r.CatalogHash.Length!=64 || !r.CatalogHash.All(Uri.IsHexDigit)) ||
            !history.Any(r=>r.Version==16 && r.ManifestHash==V16ReleaseHash) ||
            auth.Version>=18 && !history.Any(r=>r.Version==17 && r.ManifestHash==V17ReleaseHash) ||
            current is null || legacy is null || current.ManifestHash!=auth.ReleaseHash || legacy.ManifestHash!=V15ReleaseHash ||
            current.CatalogHash!=legacy.CatalogHash || legacy.CatalogHash!=ReviewedV15ApplicationHash)
            throw new InvalidOperationException("Runtime security history is not authorized.");
    }

    private static async Task ValidateControlAsync(SqlConnection connection, SqlTransaction? transaction,string name,CancellationToken token)
    {
        var columns = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(c.name COLLATE DATABASE_DEFAULT,'|',TYPE_NAME(c.system_type_id) COLLATE DATABASE_DEFAULT,'|',c.max_length,'|',c.is_nullable,'|',c.is_identity,'|',c.is_computed,'|',c.scale,'|',
                (CASE WHEN c.collation_name IS NULL THEN '-' WHEN c.collation_name COLLATE DATABASE_DEFAULT=CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation')) THEN '$database' ELSE c.collation_name END) COLLATE DATABASE_DEFAULT)
            FROM sys.columns c WHERE c.object_id=OBJECT_ID(@name) ORDER BY c.column_id
            """,new { name="dbo."+name },transaction,cancellationToken:token))).ToArray();
        if (!ExpectedColumns(name).SequenceEqual(columns)) throw new InvalidOperationException("Deployment control-table columns differ: " + name);
        var shape = await connection.QuerySingleAsync<ControlShape>(new CommandDefinition("""
            SELECT USER_NAME(COALESCE(t.principal_id,s.principal_id)) Owner,t.temporal_type Temporal,t.is_memory_optimized MemoryOptimized,
                (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=t.object_id) Checks,
                (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=t.object_id OR referenced_object_id=t.object_id) ForeignKeys,
                (SELECT COUNT(*) FROM sys.triggers WHERE parent_id=t.object_id) Triggers
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.object_id=OBJECT_ID(@name)
            """,new { name="dbo."+name },transaction,cancellationToken:token));
        if (shape.Owner != "dbo" || shape.Temporal!=0 || shape.MemoryOptimized || shape.Checks!=0 || shape.ForeignKeys!=0 || shape.Triggers!=0)
            throw new InvalidOperationException("Deployment control-table shape/ownership differs: " + name);
        var indexes = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(i.is_primary_key,'|',i.is_unique,'|',i.type_desc COLLATE DATABASE_DEFAULT,'|',i.is_disabled,'|',i.has_filter,'|',
                (SELECT STRING_AGG(CONVERT(nvarchar(max),CONCAT(c.name COLLATE DATABASE_DEFAULT,':',ic.key_ordinal,':',ic.is_descending_key,':',ic.is_included_column)),',')
                 WITHIN GROUP(ORDER BY ic.index_column_id) FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                 WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id))
            FROM sys.indexes i WHERE i.object_id=OBJECT_ID(@name) AND i.index_id>0
            """,new { name="dbo."+name },transaction,cancellationToken:token))).ToArray();
        var primary = name switch { "AvklareDeploymentJournal"=>"ScriptName", "AvklareDeploymentRelease"=>"Stream", _=>"Version" };
        var expectedIndexes = new List<string> { $"1|1|CLUSTERED|0|0|{primary}:1:0:0" };
        if (name=="AvklareDeploymentJournal") expectedIndexes.Add("0|1|NONCLUSTERED|0|0|Ordinal:1:0:0");
        Equal(expectedIndexes,indexes,"Deployment control indexes");
        var defaults = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(COL_NAME(parent_object_id,parent_column_id) COLLATE DATABASE_DEFAULT,'|',definition COLLATE DATABASE_DEFAULT) FROM sys.default_constraints WHERE parent_object_id=OBJECT_ID(@name)
            """,new { name="dbo."+name },transaction,cancellationToken:token))).ToArray();
        Equal(name=="AvklareDeploymentJournal" ? ["appliedatutc|sysutcdatetime"] : [],
            defaults.Select(d=>Regex.Replace(d.ToLowerInvariant(),@"[\s()\[\]]","")),"Deployment control defaults");
    }

    private static string[] ExpectedColumns(string table) => table switch
    {
        "AvklareDeploymentJournal" => ["ScriptName|nvarchar|1024|0|0|0|0|$database", "Ordinal|int|4|0|0|0|0|-", "Sha256|binary|32|0|0|0|0|-", "AppliedAtUtc|datetime2|8|0|0|0|7|-"],
        "AvklareDeploymentRelease" => ["Stream|nvarchar|256|0|0|0|0|$database", "Version|int|4|0|0|0|0|-", "ManifestHash|char|64|0|0|0|0|Latin1_General_100_BIN2", "CatalogHash|char|64|0|0|0|0|Latin1_General_100_BIN2"],
        "AvklareDeploymentSecurityHistory" => ["Version|int|4|0|0|0|0|-", "ManifestHash|char|64|0|0|0|0|Latin1_General_100_BIN2", "CatalogHash|char|64|0|0|0|0|Latin1_General_100_BIN2", "ContractHash|char|64|0|0|0|0|Latin1_General_100_BIN2"],
        _ => throw new ArgumentException("Unknown control table.")
    };
    private static void Equal(IEnumerable<string> expected,IEnumerable<string> actual,string label)
    {
        var expectedRows=expected.Order(StringComparer.Ordinal).ToArray();
        var actualRows=actual.Order(StringComparer.Ordinal).ToArray();
        var missing=expectedRows.Except(actualRows,StringComparer.Ordinal).ToArray();
        var extra=actualRows.Except(expectedRows,StringComparer.Ordinal).ToArray();
        if (!expectedRows.SequenceEqual(actualRows)) throw new InvalidOperationException($"{label} mismatch ({expectedRows.Length}/{actualRows.Length}); missing=[{string.Join(';',missing)}], extra=[{string.Join(';',extra)}].");
    }
    private sealed record ControlShape(string Owner,byte Temporal,bool MemoryOptimized,int Checks,int ForeignKeys,int Triggers);
    private sealed record ObjectIdentity(string Name,string SchemaName,string ObjectName,string Type);
    private sealed record EffectivePermission(string PermissionName,string? Subentity);
    private sealed record HistoryRow(int Version,string ManifestHash,string CatalogHash,string ContractHash);
}
