using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public static class ManagedWalletSecurity
{
    private const string Role = "AvklareManagedRuntime";
    private static readonly string[] Grants =
    [
        "OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease|SELECT|GRANT|dbo|0",
        "OBJECT_OR_COLUMN|managed.Owner|EXECUTE|GRANT|dbo|0",
        "OBJECT_OR_COLUMN|managed.Work|EXECUTE|GRANT|dbo|0",
        "SCHEMA|managed|VIEW DEFINITION|GRANT|dbo|0"
    ];
    private static readonly (string Table, string Columns)[] Catalog =
    [
        ("Policy", "Id:int:4:0,Generation:varchar:64:1,FundingEpoch:uniqueidentifier:16:1,AmountDrops:bigint:8:1,WalletFloorUtc:datetime2:8:0"),
        ("Wallet", "WalletId:uniqueidentifier:16:0,Envelope:varbinary:93:0,CreatedUtc:datetime2:8:0"),
        ("Operation", "OperationId:uniqueidentifier:16:0,WalletId:uniqueidentifier:16:0,OwnerId:nvarchar:128:0,Stamp:nvarchar:512:0,Kind:varchar:8:0,RequestHash:binary:32:0,Label:nvarchar:200:1,Version:bigint:8:1,Address:varchar:35:1,Generation:varchar:64:1,Epoch:uniqueidentifier:16:1,AmountDrops:bigint:8:1,CreatedUtc:datetime2:8:0,State:varchar:12:0,Fence:bigint:8:0,LeaseUtc:datetime2:8:1,Claims:tinyint:1:0,Passes:tinyint:1:0,DispatchedUtc:datetime2:8:1,AnchorIndex:bigint:8:1,AnchorHash:char:64:1"),
        ("Receipt", "OperationId:uniqueidentifier:16:0,Outcome:varchar:12:0,TransactionHash:char:64:1,RecordedUtc:datetime2:8:0"),
        ("Observation", "OperationId:uniqueidentifier:16:0,Pass:tinyint:1:0,Outcome:varchar:16:0,TransactionHash:char:64:1,LedgerHash:char:64:1,LedgerIndex:bigint:8:1,Destination:varchar:35:1,Sender:varchar:35:1,DeliveredDrops:bigint:8:1,FeeDrops:bigint:8:1,EvidenceHash:binary:32:0,RecordedUtc:datetime2:8:0")
    ];

    public static string Source => ReadSource("024_ManagedWallets.sql");
    public static string RetirementSource => ReadSource("025_ManagedRetirement.sql");
    public static string LiveSource => ReadSource("026_ManagedLiveEvidence.sql");
    public static string ScopedClaimSource => ReadSource("027_ManagedScopedClaim.sql");
    public static string GuidedDemoSource => ReadSource("029_GuidedDemo.sql");

    private static string ReadSource(string name)
    {
        using var stream = typeof(ManagedWalletSecurity).Assembly.GetManifestResourceStream(
            "Avklare.Recon.Data.Migrations." + name)!;
        using var reader = new StreamReader(stream);
        return Canonical(reader.ReadToEnd());
    }

    internal static string CapacityTrigger => ModuleSource(Source, "CREATE TRIGGER portfolio.ManagedCapacity");

    private static string Canonical(string sql) => sql.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string ModuleSource(string source, string declaration) => Regex.Split(source, @"^\s*GO\s*$", RegexOptions.Multiline)
        .Select(Canonical).Single(batch => batch.StartsWith(declaration, StringComparison.Ordinal));

    private static string CanonicalProcedure(string sql)
    {
        var normalized = Canonical(sql);
        return normalized.StartsWith("ALTER PROCEDURE ", StringComparison.Ordinal) ? "CREATE" + normalized[5..] : normalized;
    }

    private static void Equal(IEnumerable<string> expected, IEnumerable<string> actual, string boundary)
    {
        if (!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException($"Managed wallet {boundary} differs from reviewed source.");
    }

    public static async Task ValidateSchemaAsync(SqlConnection c, SqlTransaction? tx = null, CancellationToken token = default, int version = 25)
    {
        CommandDefinition Query(string sql) => new(sql, new { Role }, tx, cancellationToken: token);

        var expected = new[] { "Owner", "Work" }.Select(name => version >= 26
            ? CanonicalProcedure(ModuleSource(version >= 27 ? LiveSource : RetirementSource, "ALTER PROCEDURE managed." + name))
            : ModuleSource(Source, "CREATE PROCEDURE managed." + name))
            .Append(ModuleSource(Source, "CREATE PROCEDURE managed.ConfigureFunding"));
        if (version >= 28)
            expected = expected.Append(ModuleSource(ScopedClaimSource, "CREATE PROCEDURE managed.ClaimScoped"));
        if (version >= 30)
            expected = expected.Append(ModuleSource(GuidedDemoSource, "CREATE PROCEDURE managed.GuidedDemo"));
        Equal(expected,
            (await c.QueryAsync<string>(Query("""
                SELECT m.definition FROM sys.sql_modules m JOIN sys.objects o ON o.object_id=m.object_id
                WHERE o.schema_id=SCHEMA_ID('managed') AND m.execute_as_principal_id IS NULL AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1
                """))).Select(CanonicalProcedure), "modules");
        var catalog = Catalog.AsEnumerable();
        if (version >= 27)
            catalog = catalog.Append(("LiveIntent", "OperationId:uniqueidentifier:16:0"))
                .Append(("NetworkEvidence", "OperationId:uniqueidentifier:16:0,Stage:varchar:7:0,Pass:tinyint:1:0,Payload:nvarchar:-1:0,PayloadHash:binary:32:0,RecordedUtc:datetime2:8:0"));
        if (version >= 30)
            catalog = catalog.Append(("DemoCapture", "RunId:uniqueidentifier:16:0,OwnerId:nvarchar:128:0,FundingA:uniqueidentifier:16:0,FundingB:uniqueidentifier:16:0,WalletA:uniqueidentifier:16:0,WalletB:uniqueidentifier:16:0,FundingInputs:nvarchar:-1:0,FundingHash:binary:32:0,Capture:nvarchar:-1:0,CaptureHash:binary:32:0,RecordedUtc:datetime2:8:0"));
        Equal(catalog.Select(t => t.Table), await c.QueryAsync<string>(Query("""
            SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID('managed') AND temporal_type=0 AND is_memory_optimized=0
            """)), "tables");
        Equal(catalog.Select(t => t.Table + "|" + t.Columns), await c.QueryAsync<string>(Query("""
            SELECT CONCAT(t.name,'|',STRING_AGG(CONVERT(nvarchar(max),CONCAT(c.name,':',TYPE_NAME(c.system_type_id),':',
              c.max_length,':',c.is_nullable)),',') WITHIN GROUP(ORDER BY c.column_id))
            FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('managed')
              AND c.is_computed=0 AND c.is_sparse=0 AND c.is_identity=0 AND c.system_type_id=c.user_type_id
            GROUP BY t.name
            """)), "columns");
        if (version >= 27)
            Equal(["LiveIntent|OperationId|Operation|OperationId", "NetworkEvidence|OperationId|LiveIntent|OperationId"],
                await c.QueryAsync<string>(Query("""
                    SELECT CONCAT(OBJECT_NAME(f.parent_object_id),'|',COL_NAME(k.parent_object_id,k.parent_column_id),'|',
                        OBJECT_NAME(f.referenced_object_id),'|',COL_NAME(k.referenced_object_id,k.referenced_column_id))
                    FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id
                    WHERE f.parent_object_id IN(OBJECT_ID('managed.LiveIntent'),OBJECT_ID('managed.NetworkEvidence'))
                      AND OBJECT_SCHEMA_NAME(f.referenced_object_id)='managed'
                    """)), "network evidence foreign keys");
        if (version >= 30)
        {
            Equal(["FundingA|Operation", "FundingB|Operation", "WalletA|Wallet", "WalletB|Wallet"],
                await c.QueryAsync<string>(Query("""
                    SELECT CONCAT(COL_NAME(k.parent_object_id,k.parent_column_id),'|',OBJECT_NAME(k.referenced_object_id))
                    FROM sys.foreign_key_columns k WHERE k.parent_object_id=OBJECT_ID('managed.DemoCapture')
                      AND OBJECT_SCHEMA_NAME(k.referenced_object_id)='managed'
                    """)), "guided capture funding and wallet references");
            if (await c.ExecuteScalarAsync<int>(Query("""
                SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('managed.DemoCapture')
                """)) != 3)
                throw new InvalidOperationException("Guided capture bounds differ from reviewed source.");
        }
        Equal(["Operation|UX_ManagedCreationWallet|WalletId|[Kind]='Create'",
            "Operation|UX_ManagedGenerationDispatch|WalletId,Generation|[DispatchedUtc]ISNOTNULL"],
            await c.QueryAsync<string>(Query("""
                SELECT CONCAT(t.name,'|',i.name,'|',
                    (SELECT STRING_AGG(c.name,',') WITHIN GROUP(ORDER BY ic.key_ordinal)
                     FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                     WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0),'|',
                    REPLACE(REPLACE(REPLACE(i.filter_definition,'(',''),')',''),' ',''))
                FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id
                WHERE t.schema_id=SCHEMA_ID('managed') AND i.has_filter=1 AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0
                """)), "filtered indexes");
        var grants = version >= 28
            ? Grants.Append("OBJECT_OR_COLUMN|managed.ClaimScoped|EXECUTE|GRANT|dbo|0") : Grants;
        if (version >= 30)
            grants = grants.Append("OBJECT_OR_COLUMN|managed.GuidedDemo|EXECUTE|GRANT|dbo|0");
        Equal(grants, await c.QueryAsync<string>(Query("""
            SELECT CONCAT(p.class_desc,'|',CASE WHEN p.class=3 THEN SCHEMA_NAME(p.major_id) WHEN p.class=1
                THEN CONCAT(OBJECT_SCHEMA_NAME(p.major_id),'.',OBJECT_NAME(p.major_id)) ELSE CONVERT(varchar(30),p.major_id) END,
                '|',p.permission_name,'|',p.state_desc,'|',USER_NAME(p.grantor_principal_id),'|',p.minor_id)
            FROM sys.database_permissions p WHERE p.grantee_principal_id=USER_ID(@Role)
            """)), "role permissions");
        if (await c.ExecuteScalarAsync<int>(Query("""
            SELECT (SELECT COUNT(*) FROM sys.schemas WHERE name='managed' AND principal_id=USER_ID('dbo'))+
              (SELECT COUNT(*) FROM sys.database_principals WHERE name=@Role AND type='R' AND owning_principal_id=USER_ID('dbo'))-
              (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('managed') AND
                  (principal_id IS NOT NULL OR type NOT IN('U','P','PK','F','C','D','UQ')))-
              (SELECT COUNT(*) FROM sys.database_role_members e JOIN sys.database_principals p ON p.principal_id=e.member_principal_id
                  WHERE e.member_principal_id=USER_ID(@Role) OR (e.role_principal_id=USER_ID(@Role) AND p.type='R'))-
              (SELECT COUNT(*) FROM sys.database_permissions p WHERE p.grantee_principal_id<>USER_ID(@Role) AND
                  ((p.class=3 AND p.major_id=SCHEMA_ID('managed')) OR (p.class=1 AND OBJECT_SCHEMA_NAME(p.major_id)='managed')))-
              (SELECT COUNT(*) FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('managed') AND
                  (is_disabled=1 OR is_not_trusted=1 OR delete_referential_action<>0 OR update_referential_action<>0))-
              (SELECT COUNT(*) FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('managed') AND (is_disabled=1 OR is_not_trusted=1))
            """)) != 2) throw new InvalidOperationException("Managed wallet schema or role boundary differs.");
    }

    internal static async Task ValidateRuntimeAsync(SqlConnection c, CancellationToken token, int version, SqlTransaction? tx = null)
    {
        CommandDefinition Query(string sql) => new(sql, new { Role }, transaction: tx, cancellationToken: token);
        Equal(["public", Role], await c.QueryAsync<string>(Query(
            "SELECT name FROM sys.user_token WHERE type IN('ROLE','DATABASE ROLE','APPLICATION ROLE')")), "runtime token");
        if (await c.ExecuteScalarAsync<int>(Query("""
            SELECT (SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY' AND name NOT IN(USER_NAME() COLLATE DATABASE_DEFAULT,'public',@Role))+
              (SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND NOT(class=0 AND state='G' AND permission_name='CONNECT'))+
              (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
              (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
              (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN(SELECT principal_id FROM sys.user_token))
            """)) != 0) throw new InvalidOperationException("Excess managed runtime authority.");
        var permissions = await c.QueryAsync<string>(Query("SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')"));
        if (!permissions.Contains("CONNECT") || permissions.Except(
            ["CONNECT", "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION", "VIEW ANY COLUMN MASTER KEY DEFINITION"]).Any())
            throw new InvalidOperationException("Excess managed runtime database authority.");
        await ValidateSchemaAsync(c, tx, token, version);
        var objects = await c.QueryAsync<(string Schema, string Name)>(Query(
            "SELECT SCHEMA_NAME(schema_id),name FROM sys.objects WHERE is_ms_shipped=0 AND type IN('U','P','V','FN','IF','TF')"));
        foreach (var obj in objects)
        {
            var allowed = new List<string> { "VIEW DEFINITION", "VIEW SECURITY DEFINITION", "VIEW PERFORMANCE DEFINITION" };
            if (obj.Schema == "managed" && obj.Name is "Owner" or "Work") allowed.Add("EXECUTE");
            if (version >= 28 && obj.Schema == "managed" && obj.Name == "ClaimScoped") allowed.Add("EXECUTE");
            if (version >= 30 && obj.Schema == "managed" && obj.Name == "GuidedDemo") allowed.Add("EXECUTE");
            if (obj.Schema == "dbo" && obj.Name == "AvklareDeploymentRelease") allowed.Add("SELECT");
            if ((await c.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(@Name,'OBJECT')",
                new { Name = $"[{obj.Schema}].[{obj.Name}]" }, transaction: tx, cancellationToken: token))).Except(allowed).Any())
                throw new InvalidOperationException("Excess managed runtime object authority.");
        }
    }
}
