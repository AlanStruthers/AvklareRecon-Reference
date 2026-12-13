using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public static class OpeningSecurity
{
    public static string Source { get { using var s = typeof(OpeningSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.021_OpeningObservations.sql")!; using var r = new StreamReader(s); return r.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal); } }
    public static string CorrectionSource { get { using var s=typeof(OpeningSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.022_OpeningProbeIdentity.sql")!;using var r=new StreamReader(s);return r.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal); } }
    public static string PublicationSource
    {
        get
        {
            using var stream = typeof(OpeningSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.023_OpeningPublication.sql")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        }
    }
    private static void Equal(IEnumerable<string> expected, IEnumerable<string> actual, string kind)
    {
        if (!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal))) throw new InvalidOperationException("Opening " + kind + " differs from reviewed contract.");
    }
    public static async Task ValidateSchemaAsync(SqlConnection c, SqlTransaction? tx = null, CancellationToken token = default, bool includeExternalTargets = true, string? runtimeRole = null, int version = 24, bool webRuntime = false)
    {
        using var s = typeof(OpeningSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Security.opening-catalog.json")!;
        var expected = JsonSerializer.Deserialize<Dictionary<string, string[]>>(s)!;
        var queries = new Dictionary<string, string>
        {
            ["objects"] = "SELECT CONCAT(name COLLATE DATABASE_DEFAULT,'|',RTRIM(type) COLLATE DATABASE_DEFAULT) FROM sys.objects WHERE schema_id=SCHEMA_ID('opening') AND type IN('U','P','V','FN','IF','TF','TR','SO')",
            ["columns"] = "SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT,'|',c.name COLLATE DATABASE_DEFAULT,'|',c.column_id,'|',TYPE_NAME(c.system_type_id) COLLATE DATABASE_DEFAULT,'|',c.max_length,'|',c.is_nullable,'|',COALESCE(CASE WHEN c.collation_name COLLATE DATABASE_DEFAULT=CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation')) COLLATE DATABASE_DEFAULT THEN '$database' ELSE c.collation_name END,'-') COLLATE DATABASE_DEFAULT) FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id WHERE t.schema_id=SCHEMA_ID('opening')",
            ["keys"] = "SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT,'|',i.is_unique,'|',i.is_primary_key,'|',i.type_desc COLLATE DATABASE_DEFAULT,'|',(SELECT STRING_AGG(CONVERT(nvarchar(max),CONCAT(c.name COLLATE DATABASE_DEFAULT,':',ic.key_ordinal,':',ic.is_descending_key,':',ic.is_included_column)),',') WITHIN GROUP(ORDER BY ic.index_column_id) FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id) COLLATE DATABASE_DEFAULT) FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('opening') AND i.index_id>0",
            ["foreignKeys"] = "SELECT CONCAT(f.name COLLATE DATABASE_DEFAULT,'|',OBJECT_NAME(f.parent_object_id) COLLATE DATABASE_DEFAULT,'|',COL_NAME(fc.parent_object_id,fc.parent_column_id) COLLATE DATABASE_DEFAULT,'|',fc.constraint_column_id,'|',fc.referenced_column_id) FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id WHERE f.schema_id=SCHEMA_ID('opening')"
        };
        foreach (var (kind, sql) in queries)
        {
            try { Equal(expected[kind], await c.QueryAsync<string>(new CommandDefinition(sql, transaction: tx, cancellationToken: token)), kind); }
            catch (SqlException e) { throw new InvalidOperationException("Opening catalog query failed: " + kind, e); }
        }
        string[] targets = ["FK_OpeningOwner|identity.AspNetUsers|Id", "FK_OpeningRevision|portfolio.Revision|WalletId", "FK_OpeningRevision|portfolio.Revision|Version",
            "FK_OpeningExchangeJob|opening.Job|JobId", "FK_OpeningRequest|opening.Evidence|Hash", "FK_OpeningResponse|opening.Evidence|Hash",
            "FK_OpeningTerminalJob|opening.Job|JobId", "FK_OpeningSelectionJob|opening.Terminal|JobId", "FK_OpeningSelectionRevision|portfolio.Revision|WalletId", "FK_OpeningSelectionRevision|portfolio.Revision|Version"];
        Equal(targets.Where(t=>includeExternalTargets || t.Contains("|opening.",StringComparison.Ordinal)), await c.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(f.name COLLATE DATABASE_DEFAULT,'|',OBJECT_SCHEMA_NAME(f.referenced_object_id) COLLATE DATABASE_DEFAULT,'.',OBJECT_NAME(f.referenced_object_id) COLLATE DATABASE_DEFAULT,'|',COL_NAME(fc.referenced_object_id,fc.referenced_column_id) COLLATE DATABASE_DEFAULT)
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id WHERE f.schema_id=SCHEMA_ID('opening')
             AND (@includeExternalTargets=1 OR f.name NOT IN('FK_OpeningOwner','FK_OpeningRevision','FK_OpeningSelectionRevision'))
            """,new{includeExternalTargets},transaction:tx,cancellationToken:token)),"foreign key targets");
        static string Check(string value)
        {
            value = Regex.Replace(value, @"(\w+) IN\(([^)]+)\)", m => string.Join(" OR ", m.Groups[2].Value.Split(',').Reverse().Select(v => m.Groups[1].Value + "=" + v)), RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"(\w+(?:\(\w+\))?) BETWEEN (\d+) AND (\d+)", "$1>=$2 AND $1<=$3", RegexOptions.IgnoreCase);
            var split=value.IndexOf('|');return value[..split]+"|"+Boolean(value[(split+1)..]);
            static string Boolean(string text)
            {
                text=text.Trim();
                // Preserve boolean grouping. Removing all parentheses would authorize a changed check.
                static List<int> Positions(string s,string op)
                {
                    var result=new List<int>();var depth=0;var quoted=false;
                    for(var i=0;i<s.Length;i++)
                    {
                        if(s[i]=='\''){if(quoted && i+1<s.Length && s[i+1]=='\''){i++;continue;}quoted=!quoted;continue;}
                        if(quoted)continue;if(s[i]=='(')depth++;else if(s[i]==')')depth--;
                        else if(depth==0 && i+op.Length<=s.Length && s.AsSpan(i,op.Length).Equals(op,StringComparison.OrdinalIgnoreCase))result.Add(i);
                    }
                    return result;
                }
                while(text.StartsWith('(') && text.EndsWith(')'))
                {
                    var depth=0;var outer=true;var quoted=false;
                    for(var i=0;i<text.Length-1;i++){if(text[i]=='\'')quoted=!quoted;if(quoted)continue;if(text[i]=='(')depth++;else if(text[i]==')' && --depth==0){outer=false;break;}}
                    if(!outer)break;text=text[1..^1].Trim();
                }
                foreach(var op in new[]{" OR "," AND "})
                {
                    var positions=Positions(text,op);if(positions.Count==0)continue;
                    var parts=new List<string>();var start=0;foreach(var p in positions){parts.Add(Boolean(text[start..p]));start=p+op.Length;}parts.Add(Boolean(text[start..]));
                    return op.Trim()+"("+string.Join(',',parts)+")";
                }
                return Regex.Replace(text,@"[\s\[\]()]","").ToUpperInvariant();
            }
        }
        Equal(expected["checks"].Select(Check), (await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(OBJECT_NAME(parent_object_id),'|',definition) FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('opening')", transaction: tx, cancellationToken: token))).Select(Check), "checks");
        static string Canonical(string m)=>Regex.Replace(m.Trim(),@"\AALTER(\s+PROCEDURE\b)","CREATE$1");
        var modules = Regex.Split(Source, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => b.TrimStart().StartsWith("CREATE PROCEDURE opening.", StringComparison.Ordinal) && (version<23 || !b.TrimStart().StartsWith("CREATE PROCEDURE opening.Work",StringComparison.Ordinal))).Select(Canonical)
            .Concat(version>=23 ? Regex.Split(version>=24 ? PublicationSource : CorrectionSource,@"^\s*GO\s*$",RegexOptions.Multiline).Where(b=>b.TrimStart().StartsWith("ALTER PROCEDURE opening.Work",StringComparison.Ordinal)).Select(Canonical) : Array.Empty<string>()).ToArray();
        Equal(modules, (await c.QueryAsync<string>(new CommandDefinition("SELECT REPLACE(m.definition,CHAR(13)+CHAR(10),CHAR(10)) FROM sys.sql_modules m JOIN sys.objects o ON o.object_id=m.object_id WHERE o.schema_id=SCHEMA_ID('opening') AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1 AND m.execute_as_principal_id IS NULL", transaction: tx, cancellationToken: token))).Select(Canonical), "module source/settings");
        Equal(["opening|dbo"], await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(name,'|',USER_NAME(principal_id)) FROM sys.schemas WHERE name='opening'", transaction: tx, cancellationToken: token)), "owner");
        if (!webRuntime) Equal(new[]{"AvklareOpeningRuntime|dbo", "AvklareOpeningWorker|dbo"}.Where(r=>runtimeRole is null || r.StartsWith(runtimeRole+"|",StringComparison.Ordinal)), await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(name,'|',USER_NAME(owning_principal_id)) FROM sys.database_principals WHERE name IN('AvklareOpeningRuntime','AvklareOpeningWorker') AND (@runtimeRole IS NULL OR name=@runtimeRole) AND type='R' AND is_fixed_role=0", new{runtimeRole}, transaction: tx, cancellationToken: token)), "roles");
        var grants = new[] { "AvklareOpeningRuntime|OBJECT_OR_COLUMN|opening.Owner|EXECUTE|GRANT|dbo|0", "AvklareOpeningWorker|OBJECT_OR_COLUMN|opening.Work|EXECUTE|GRANT|dbo|0", "AvklareOpeningRuntime|SCHEMA|opening|VIEW DEFINITION|GRANT|dbo|0", "AvklareOpeningWorker|SCHEMA|opening|VIEW DEFINITION|GRANT|dbo|0" }.ToList();
        if (await c.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT OBJECT_ID('dbo.AvklareDeploymentRelease')", transaction: tx, cancellationToken: token)) is not null)
            grants.AddRange(new[] { "AvklareOpeningRuntime", "AvklareOpeningWorker" }.Select(r => r + "|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease|SELECT|GRANT|dbo|0"));
        // SQL metadata deliberately hides the other dedicated role. Deployment validates both;
        // each runtime independently validates its visible grants and effective privileges.
        if (!webRuntime) Equal(grants.Where(g=>runtimeRole is null || g.StartsWith(runtimeRole+"|",StringComparison.Ordinal)), await c.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(USER_NAME(grantee_principal_id),'|',class_desc,'|',CASE WHEN class=3 THEN SCHEMA_NAME(major_id) WHEN class=1 THEN CONCAT(OBJECT_SCHEMA_NAME(major_id),'.',OBJECT_NAME(major_id)) ELSE CONVERT(varchar(12),major_id) END,'|',permission_name,'|',state_desc,'|',USER_NAME(grantor_principal_id),'|',minor_id)
            FROM sys.database_permissions WHERE (@version<29 OR grantee_principal_id<>ISNULL(USER_ID('AvklareWebRuntime'),-1)) AND (@runtimeRole IS NULL OR grantee_principal_id=USER_ID(@runtimeRole)) AND (grantee_principal_id IN(USER_ID('AvklareOpeningRuntime'),USER_ID('AvklareOpeningWorker')) OR (class=3 AND major_id=SCHEMA_ID('opening')) OR (class=1 AND OBJECT_SCHEMA_NAME(major_id)='opening'))
            """, new{runtimeRole,version}, transaction: tx, cancellationToken: token)), "complete permissions");
        if (await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('opening') AND principal_id IS NOT NULL)+
             (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('opening') AND type NOT IN('U','P','PK','F','C','UQ'))+
             (SELECT COUNT(*) FROM sys.database_role_members e JOIN sys.database_principals p ON p.principal_id=e.member_principal_id WHERE e.member_principal_id IN(USER_ID('AvklareOpeningRuntime'),USER_ID('AvklareOpeningWorker')) OR (e.role_principal_id IN(USER_ID('AvklareOpeningRuntime'),USER_ID('AvklareOpeningWorker')) AND p.type='R'))+
             (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('opening') AND (temporal_type<>0 OR is_memory_optimized=1))+
             (SELECT COUNT(*) FROM sys.columns WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('opening')) AND (is_identity=1 OR is_computed=1 OR is_sparse=1 OR system_type_id<>user_type_id OR scale<>CASE WHEN TYPE_NAME(system_type_id)='datetime2' THEN 7 ELSE 0 END))+
             (SELECT COUNT(*) FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('opening') AND (is_disabled=1 OR is_not_trusted=1))+
             (SELECT COUNT(*) FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('opening') AND (is_disabled=1 OR is_not_trusted=1 OR delete_referential_action<>0 OR update_referential_action<>0))+
             (SELECT COUNT(*) FROM sys.indexes WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('opening')) AND (is_disabled=1 OR ignore_dup_key=1 OR is_hypothetical=1 OR has_filter=1))+
             (SELECT COUNT(*) FROM sys.default_constraints WHERE schema_id=SCHEMA_ID('opening'))
            """, transaction: tx, cancellationToken: token)) != 0) throw new InvalidOperationException("Unexpected opening catalog settings.");
    }
    public static async Task ValidateRuntimeAsync(SqlConnection c, bool worker, CancellationToken token, int version = 24)
    {
        var role = worker ? "AvklareOpeningWorker" : "AvklareOpeningRuntime";
        Equal(["public", role], await c.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.user_token WHERE type IN('ROLE','DATABASE ROLE','APPLICATION ROLE')", cancellationToken: token)), "runtime roles");
        if (await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY' AND name NOT IN(USER_NAME() COLLATE DATABASE_DEFAULT,'public',@role))+
             (SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND NOT(class=0 AND state='G' AND permission_name='CONNECT'))+
             (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
             (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
             (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN(SELECT principal_id FROM sys.user_token))
            """, new { role }, cancellationToken: token)) != 0) throw new InvalidOperationException("Unapproved opening principal authority.");
        Equal(["CONNECT", "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION", "VIEW ANY COLUMN MASTER KEY DEFINITION"], await c.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')", cancellationToken: token)), "database authority");
        await ValidateSchemaAsync(c, token: token, includeExternalTargets:false, runtimeRole:role, version:version);
        foreach (var obj in await c.QueryAsync<(string Schema, string Name)>(new CommandDefinition("SELECT SCHEMA_NAME(schema_id),name FROM sys.objects WHERE is_ms_shipped=0 AND type IN('U','P','V','FN','IF','TF')", cancellationToken: token)))
        {
            var allowed = new List<string> { "VIEW DEFINITION", "VIEW SECURITY DEFINITION", "VIEW PERFORMANCE DEFINITION" };
            if (obj.Schema == "opening" && obj.Name == (worker ? "Work" : "Owner")) allowed.Add("EXECUTE");
            if (obj.Schema == "dbo" && obj.Name == "AvklareDeploymentRelease") allowed.Add("SELECT");
            if ((await c.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(@name,'OBJECT')", new { name = $"[{obj.Schema}].[{obj.Name}]" }, cancellationToken: token))).Except(allowed).Any()) throw new InvalidOperationException("Unapproved effective opening privilege.");
        }
    }
}
