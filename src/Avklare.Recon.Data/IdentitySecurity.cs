using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

// Independent expectations are reconstructed from the immutable, reviewed migration source.
// No expected catalog is harvested from a live target.
public static class IdentitySecurity
{
    public static string Source
    {
        get
        {
            using var input=typeof(IdentitySecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.016_ApplicationIdentity.sql")!;
            using var reader=new StreamReader(input,Encoding.UTF8);
            return reader.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal);
        }
    }
    public static string CorrectionSource
    {
        get
        {
            using var input=typeof(IdentitySecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.017_IdentityLeastPrivilege.sql")!;
            using var reader=new StreamReader(input,Encoding.UTF8);
            return reader.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal);
        }
    }
    private static string Clean(string value) => Regex.Replace(value,@"[\[\]\s()]","").ToUpperInvariant();
    private static void Equal(IEnumerable<string> expected,IEnumerable<string> actual,string label)
    {
        if (!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("Identity contract mismatch: "+label);
    }
    public static async Task ValidateSchemaAsync(SqlConnection connection,SqlTransaction? transaction=null,CancellationToken token=default,bool includeRoleData=true,int version=18,bool webRuntime=false)
    {
        var source=Source;
        var columns=new List<string>(); var tables=new List<string>(); var foreign=new List<string>(); var indexes=new List<string>();
        foreach (Match table in Regex.Matches(source,@"CREATE TABLE \[identity\]\.\[(\w+)\] \((.*?)\n\);",RegexOptions.Singleline))
        {
            var name=table.Groups[1].Value; tables.Add(name); var body=table.Groups[2].Value; var ordinal=0;
            foreach (var line in body.Split('\n'))
            {
                var column=Regex.Match(line,@"^\s*\[?(\w+)\]?\s+(nvarchar|varchar|bit|int|bigint|datetimeoffset|datetime2)(?:\((max|\d+)\))?\s+(.*)",RegexOptions.IgnoreCase);
                if (!column.Success) continue;
                var type=column.Groups[2].Value.ToLowerInvariant(); var size=column.Groups[3].Value;
                var length=type switch { "nvarchar"=>size=="max" ? -1 : int.Parse(size)*2,"varchar"=>int.Parse(size),"bit"=>1,"int"=>4,"datetimeoffset"=>10,_=>8 };
                var rest=column.Groups[4].Value;
                columns.Add($"{name}|{++ordinal}|{column.Groups[1].Value}|{type}|{length}|{(rest.Contains("NULL")&&!rest.Contains("NOT NULL")?1:0)}|{(rest.Contains("IDENTITY")?1:0)}|{(type is "datetimeoffset" or "datetime2"?7:0)}");
            }
            var pk=Regex.Match(body,@"PRIMARY KEY \(([^)]+)\)");
            var pkColumns=pk.Success ? Clean(pk.Groups[1].Value) : "EVENTID";
            indexes.Add($"{name}|$primary|1|1|CLUSTERED|0||{string.Join(',',pkColumns.Split(',').Select((c,i)=>$"{c}:{i+1}:0:0"))}");
            foreach (Match fk in Regex.Matches(body,@"CONSTRAINT \[(\w+)\] FOREIGN KEY \(\[(\w+)\]\) REFERENCES \[identity\]\.\[(\w+)\] \(\[(\w+)\]\) ON DELETE (CASCADE|NO ACTION)"))
                foreign.Add($"{name}|{fk.Groups[1].Value}|{fk.Groups[2].Value}|{fk.Groups[3].Value}|{fk.Groups[4].Value}|{fk.Groups[5].Value.Replace(' ','_')}|0|0");
        }
        foreach (Match index in Regex.Matches(source,@"CREATE (UNIQUE )?INDEX \[?(\w+)\]? ON \[identity\]\.\[?(\w+)\]?\s*\(([^)]+)\)(?: WHERE ([^;]+))?;"))
            indexes.Add($"{index.Groups[3].Value}|{index.Groups[2].Value}|{(index.Groups[1].Success?1:0)}|0|NONCLUSTERED|0|{Clean(index.Groups[5].Value)}|{string.Join(',',Clean(index.Groups[4].Value).Split(',').Select((c,i)=>$"{c}:{i+1}:0:0"))}");
        Equal(tables,await connection.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID('identity')",transaction:transaction,cancellationToken:token)),"tables");
        Equal(columns,await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT,'|',c.column_id,'|',c.name COLLATE DATABASE_DEFAULT,'|',TYPE_NAME(c.system_type_id) COLLATE DATABASE_DEFAULT,'|',c.max_length,'|',c.is_nullable,'|',c.is_identity,'|',c.scale)
            FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('identity')
            """,transaction:transaction,cancellationToken:token)),"columns");
        var actualIndexes=await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT,'|',CASE WHEN i.is_primary_key=1 THEN '$primary' ELSE i.name COLLATE DATABASE_DEFAULT END,'|',i.is_unique,'|',i.is_primary_key,'|',i.type_desc COLLATE DATABASE_DEFAULT,'|',i.is_disabled,'|',
              UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition COLLATE DATABASE_DEFAULT,''),'[',''),']',''),' ',''),'(',''),')','')),'|',
              (SELECT STRING_AGG(CONVERT(nvarchar(max),CONCAT(UPPER(c.name COLLATE DATABASE_DEFAULT),':',ic.key_ordinal,':',ic.is_descending_key,':',ic.is_included_column)),',') WITHIN GROUP(ORDER BY ic.index_column_id)
               FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id))
            FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('identity') AND i.index_id>0
            """,transaction:transaction,cancellationToken:token));
        Equal(indexes,actualIndexes,"indexes");
        Equal(foreign,await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(OBJECT_NAME(f.parent_object_id) COLLATE DATABASE_DEFAULT,'|',f.name COLLATE DATABASE_DEFAULT,'|',COL_NAME(fc.parent_object_id,fc.parent_column_id) COLLATE DATABASE_DEFAULT,'|',OBJECT_NAME(f.referenced_object_id) COLLATE DATABASE_DEFAULT,'|',COL_NAME(fc.referenced_object_id,fc.referenced_column_id) COLLATE DATABASE_DEFAULT,'|',f.delete_referential_action_desc COLLATE DATABASE_DEFAULT,'|',f.is_not_trusted,'|',f.is_disabled)
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id WHERE f.schema_id=SCHEMA_ID('identity')
            """,transaction:transaction,cancellationToken:token)),"foreign keys");
        var modules=Regex.Split(source,@"^\s*GO\s*$",RegexOptions.Multiline).Where(b=>b.TrimStart().StartsWith("CREATE PROCEDURE",StringComparison.Ordinal)).Select(b=>b.Trim()).ToArray();
        Equal(modules,(await connection.QueryAsync<string>(new CommandDefinition("SELECT REPLACE(m.definition,CHAR(13)+CHAR(10),CHAR(10)) FROM sys.sql_modules m JOIN sys.objects o ON o.object_id=m.object_id WHERE o.schema_id=SCHEMA_ID('identity') AND m.execute_as_principal_id IS NULL AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1",transaction:transaction,cancellationToken:token))).Select(s=>s.Trim()),"procedure definitions/settings");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('identity') AND type NOT IN ('U','P','PK','F','D'))+
             (SELECT COUNT(*) FROM sys.columns WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('identity')) AND (is_computed=1 OR is_sparse=1 OR is_rowguidcol=1 OR system_type_id<>user_type_id OR
                 (collation_name IS NOT NULL AND collation_name COLLATE DATABASE_DEFAULT<>CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation')) COLLATE DATABASE_DEFAULT)))+
             (SELECT COUNT(*) FROM sys.identity_columns WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('identity')) AND (CONVERT(bigint,seed_value)<>1 OR CONVERT(bigint,increment_value)<>1 OR is_not_for_replication=1))+
             (SELECT COUNT(*) FROM sys.indexes WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('identity')) AND (is_hypothetical=1 OR ignore_dup_key=1))+
             (SELECT COUNT(*) FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('identity') AND (update_referential_action<>0 OR is_not_for_replication=1))+
             (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('identity') AND (temporal_type<>0 OR is_memory_optimized=1))+
             (SELECT COUNT(*) FROM sys.objects o WHERE o.schema_id=SCHEMA_ID('identity') AND COALESCE(o.principal_id,USER_ID('dbo'))<>USER_ID('dbo'))
            """,transaction:transaction,cancellationToken:token))!=0 ||
            await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT USER_NAME(principal_id) COLLATE DATABASE_DEFAULT FROM sys.schemas WHERE name='identity'",transaction:transaction,cancellationToken:token))!="dbo")
            throw new InvalidOperationException("Unexpected Identity objects/settings/ownership.");
        var defaults=await connection.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(OBJECT_NAME(parent_object_id) COLLATE DATABASE_DEFAULT,'|',COL_NAME(parent_object_id,parent_column_id) COLLATE DATABASE_DEFAULT,'|',definition) FROM sys.default_constraints WHERE schema_id=SCHEMA_ID('identity')",transaction:transaction,cancellationToken:token));
        Equal([Clean("SecurityEvent|OccurredAtUtc|sysutcdatetime")],defaults.Select(Clean),"defaults");
        var expectedPermissions=new List<string>();
        if(await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT OBJECT_ID('dbo.AvklareDeploymentRelease')",transaction:transaction,cancellationToken:token)) is not null)
            expectedPermissions.Add("AvklareIdentityRuntime|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease|SELECT|GRANT|dbo|0");
        foreach (Match grant in Regex.Matches(source+(version>=18 ? "\n"+CorrectionSource : ""),@"(GRANT|REVOKE) (.+?) ON (SCHEMA::)?\[identity\](?:\.\[?(\w+)\]?)? (?:TO|FROM) AvklareIdentityRuntime;"))
            foreach (var permission in grant.Groups[2].Value.Split(','))
            {
                var row=$"AvklareIdentityRuntime|{(grant.Groups[3].Success?"SCHEMA":"OBJECT_OR_COLUMN")}|{(grant.Groups[3].Success?"identity":"identity."+grant.Groups[4].Value)}|{permission.Trim()}|GRANT|dbo|0";
                if(grant.Groups[1].Value=="REVOKE") expectedPermissions.Remove(row); else expectedPermissions.Add(row);
            }
        if (!webRuntime) Equal(expectedPermissions,await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(USER_NAME(p.grantee_principal_id) COLLATE DATABASE_DEFAULT,'|',p.class_desc COLLATE DATABASE_DEFAULT,'|',CASE WHEN p.class=3 THEN SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT ELSE CONCAT(OBJECT_SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT,'.',OBJECT_NAME(p.major_id) COLLATE DATABASE_DEFAULT) END,'|',p.permission_name COLLATE DATABASE_DEFAULT,'|',p.state_desc COLLATE DATABASE_DEFAULT,'|',USER_NAME(p.grantor_principal_id) COLLATE DATABASE_DEFAULT,'|',p.minor_id)
            FROM sys.database_permissions p WHERE (@version<29 OR p.grantee_principal_id<>ISNULL(USER_ID('AvklareWebRuntime'),-1)) AND (p.grantee_principal_id=USER_ID('AvklareIdentityRuntime') OR (p.class=3 AND SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT='identity') OR (p.class=1 AND OBJECT_SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT='identity'))
            """,new{version},transaction:transaction,cancellationToken:token)),"permissions");
        if(includeRoleData) Equal(["Administrator|Administrator|ADMINISTRATOR|fixed-v1","Accountant|Accountant|ACCOUNTANT|fixed-v1","Viewer|Viewer|VIEWER|fixed-v1"],
            await connection.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(Id,'|',Name,'|',NormalizedName,'|',ConcurrencyStamp) FROM [identity].AspNetRoles",transaction:transaction,cancellationToken:token)),"fixed application roles");
        if(!webRuntime && await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.database_principals WHERE name='AvklareIdentityRuntime' AND type='R' AND is_fixed_role=0 AND owning_principal_id=USER_ID('dbo'))-
              (SELECT COUNT(*) FROM sys.database_role_members e JOIN sys.database_principals m ON m.principal_id=e.member_principal_id WHERE e.member_principal_id=USER_ID('AvklareIdentityRuntime') OR (e.role_principal_id=USER_ID('AvklareIdentityRuntime') AND m.type='R'))
            """,transaction:transaction,cancellationToken:token))!=1)
            throw new InvalidOperationException("Identity role definition, ownership or nesting differs.");
    }
    public static async Task ValidateRuntimeAsync(SqlConnection connection,CancellationToken token,int version=18)
    {
        if (await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME('identity','SCHEMA','VIEW DEFINITION')",cancellationToken:token))!=1)
            throw new InvalidOperationException("Identity metadata and required reads must be completely visible.");
        Equal(["public",IdentityDatabase.RuntimeRole],await connection.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.user_token WHERE type IN('ROLE','DATABASE ROLE','APPLICATION ROLE')",cancellationToken:token)),"runtime roles");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY' AND name NOT IN(USER_NAME() COLLATE DATABASE_DEFAULT,'public','AvklareIdentityRuntime'))+
              (SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND NOT(class=0 AND state='G' AND permission_name='CONNECT'))+
              (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
              (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
              (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN(SELECT principal_id FROM sys.user_token))
            """,cancellationToken:token))!=0) throw new InvalidOperationException("Unapproved Identity runtime authority.");
        var database=await connection.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')",cancellationToken:token));
        if (!database.Contains("CONNECT") || database.Except(["CONNECT","VIEW ANY COLUMN ENCRYPTION KEY DEFINITION","VIEW ANY COLUMN MASTER KEY DEFINITION"]).Any())
            throw new InvalidOperationException("Unapproved Identity database privileges.");
        await ValidateSchemaAsync(connection,token:token,version:version);
        foreach(var table in new[]{"AspNetUsers","AspNetUserRoles","AspNetUserTokens","AspNetRoles","AspNetUserClaims","AspNetRoleClaims"})
            foreach(var permission in table switch {
                "AspNetUsers" or "AspNetUserTokens"=>new[]{"SELECT","INSERT","UPDATE"},
                "AspNetUserRoles"=>new[]{"SELECT","INSERT","DELETE"},_=>new[]{"SELECT"}})
                if(await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(@name,'OBJECT',@permission)",new{name="identity."+table,permission},cancellationToken:token))!=1)
                    throw new InvalidOperationException("Required Identity persistence privilege is missing.");
        var objects=await connection.QueryAsync<(string Schema,string Name)>(new CommandDefinition("SELECT SCHEMA_NAME(schema_id) COLLATE DATABASE_DEFAULT,name FROM sys.objects WHERE is_ms_shipped=0 AND type IN('U','P','V','FN','IF','TF')",cancellationToken:token));
        foreach (var obj in objects)
        {
            var allowed=new List<string>{"VIEW DEFINITION","VIEW SECURITY DEFINITION","VIEW PERFORMANCE DEFINITION"};
            if (obj.Schema=="identity")
            {
                if(obj.Name is "AspNetUsers" or "AspNetUserRoles" or "AspNetUserTokens" or "AspNetRoles" or "AspNetUserClaims" or "AspNetRoleClaims") allowed.Add("SELECT");
                if (obj.Name is "AspNetUsers" or "AspNetUserTokens") allowed.AddRange(["INSERT","UPDATE"]);
                if (obj.Name=="AspNetUserRoles") allowed.AddRange(["INSERT","DELETE"]);
                if (obj.Name is "AppendSecurityEvent" or "LockAdministration") allowed.Add("EXECUTE");
            }
            if (obj.Schema=="dbo" && obj.Name=="AvklareDeploymentRelease") allowed.Add("SELECT");
            var permissions=await connection.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(@name,'OBJECT')",new {name=$"[{obj.Schema}].[{obj.Name}]"},cancellationToken:token));
            if (permissions.Except(allowed).Any()) throw new InvalidOperationException("Unexpected effective Identity object/column privileges.");
        }
    }
}
