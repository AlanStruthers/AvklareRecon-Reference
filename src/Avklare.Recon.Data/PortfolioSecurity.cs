using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public static class PortfolioSecurity
{
    public const string RuntimeRole="AvklarePortfolioRuntime";
    public static string Source
    {
        get { using var stream=typeof(PortfolioSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.018_WalletPortfolio.sql")!;
            using var reader=new StreamReader(stream); return reader.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal); }
    }
    public static string CorrectionSource
    {
        get { using var stream=typeof(PortfolioSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.019_PortfolioDeclarationValidation.sql")!;
            using var reader=new StreamReader(stream);return reader.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal); }
    }
    public static string ShapeSource
    {
        get { using var stream=typeof(PortfolioSecurity).Assembly.GetManifestResourceStream("Avklare.Recon.Data.Migrations.020_PortfolioDeclarationShape.sql")!;
            using var reader=new StreamReader(stream);return reader.ReadToEnd().Replace("\r\n","\n",StringComparison.Ordinal); }
    }
    private static string CanonicalModule(string text)
    {
        var declaration=Regex.Match(text,@"(?m)^(?:CREATE|ALTER) (?:PROCEDURE|FUNCTION) portfolio\.");
        if(!declaration.Success) throw new InvalidOperationException("Portfolio module declaration missing.");
        return Regex.Replace(text[declaration.Index..].Trim(),@"\AALTER(\s+(?:PROCEDURE|FUNCTION)\b)","CREATE$1");
    }
    private static void Equal(IEnumerable<string> expected,IEnumerable<string> actual,string boundary)
    {
        if(!expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("Portfolio "+boundary+" differs from reviewed source.");
    }
    private static string CanonicalCheck(string expression)
    {
        expression=Regex.Replace(expression,@"(\w+) BETWEEN (\d+) AND (\d+)","$1>=$2 AND $1<=$3");
        expression=Regex.Replace(expression,@"(\w+) IN\(([^)]+)\)",m=>string.Join(" OR ",m.Groups[2].Value.Split(',').Reverse().Select(v=>m.Groups[1].Value+"="+v)));
        return Regex.Replace(expression,@"[\s\[\]()]","").ToUpperInvariant();
    }
    private static IEnumerable<string> ExpectedChecks()
    {
        var ddl=Source[..Source.IndexOf("CREATE FUNCTION",StringComparison.Ordinal)];
        foreach(Match check in Regex.Matches(ddl,@"CHECK\("))
        {
            var table=Regex.Matches(ddl[..check.Index],@"CREATE TABLE portfolio\.(\w+)").Last().Groups[1].Value;
            var start=check.Index+check.Length;var end=start;var depth=1;
            while(depth>0){if(ddl[end]=='(')depth++;if(ddl[end]==')')depth--;end++;}
            yield return table+"|"+CanonicalCheck(ddl[start..(end-1)]);
        }
    }
    public static async Task ValidateSchemaAsync(SqlConnection c,SqlTransaction? tx=null,CancellationToken token=default,bool includeIdentityTargets=true,int version=21,bool webRuntime=false)
    {
        var modules=new Dictionary<string,string>();
        foreach(var source in version>=21?new[]{Source,CorrectionSource,ShapeSource}:version>=20?new[]{Source,CorrectionSource}:new[]{Source})
            foreach(var batch in Regex.Split(source,@"^\s*GO\s*$",RegexOptions.Multiline))
            {
                var match=Regex.Match(batch,@"(?m)^(?:CREATE|ALTER) (?:PROCEDURE|FUNCTION) portfolio\.(\w+)");
                if(match.Success) modules[match.Groups[1].Value]=CanonicalModule(batch[match.Index..]);
            }
        Equal(modules.Values,(await c.QueryAsync<string>(new CommandDefinition("SELECT REPLACE(m.definition,CHAR(13)+CHAR(10),CHAR(10)) FROM sys.sql_modules m JOIN sys.objects o ON o.object_id=m.object_id WHERE o.schema_id=SCHEMA_ID('portfolio') AND o.type IN('P','FN') AND m.execute_as_principal_id IS NULL AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1",transaction:tx,cancellationToken:token))).Select(CanonicalModule),"module bodies/settings");
        var triggers = await c.QueryAsync<string>(new CommandDefinition("""
            SELECT REPLACE(m.definition,CHAR(13)+CHAR(10),CHAR(10))
            FROM sys.triggers t JOIN sys.sql_modules m ON m.object_id=t.object_id
            WHERE t.parent_id=OBJECT_ID('portfolio.Wallet') AND t.is_disabled=0 AND t.is_instead_of_trigger=0
              AND m.execute_as_principal_id IS NULL AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1
            """,transaction:tx,cancellationToken:token));
        Equal(version>=25 ? [ManagedWalletSecurity.CapacityTrigger] : [],triggers.Select(sql=>sql.Trim()),"wallet capacity trigger");
        // Explicit column contract independent of catalog observations.
        string[] columns=[
            "Policy|PolicyId|int|4|0","Policy|Mode|varchar|12|0","Policy|WalletLimit|int|4|0","Policy|RetainedWalletLimit|int|4|0","Policy|DailyCreationLimit|int|4|0","Policy|DailyRevisionLimit|int|4|0","Policy|RetainedOperationLimit|int|4|0","Policy|LookbackDays|int|4|0",
            "Wallet|WalletId|uniqueidentifier|16|0","Wallet|OwnerId|nvarchar|128|0","Wallet|Source|varchar|16|0","Wallet|Network|varchar|16|0","Wallet|Address|varchar|35|0","Wallet|Label|nvarchar|200|0","Wallet|State|varchar|7|0","Wallet|Version|bigint|8|0","Wallet|OpeningDate|date|3|0","Wallet|Balances|nvarchar|-1|0","Wallet|BoundaryStatus|varchar|16|0",
            "Revision|WalletId|uniqueidentifier|16|0","Revision|Version|bigint|8|0","Revision|OpeningDate|date|3|0","Revision|Balances|nvarchar|-1|0","Revision|ActorId|nvarchar|128|0","Revision|OccurredAtUtc|datetime2|8|0","Revision|Action|varchar|12|0",
            "Receipt|OwnerId|nvarchar|128|0","Receipt|OperationId|uniqueidentifier|16|0","Receipt|RequestHash|binary|32|0","Receipt|WalletId|uniqueidentifier|16|0","Receipt|Result|nvarchar|-1|0","Receipt|OccurredAtUtc|datetime2|8|0","Receipt|Action|varchar|12|0",
            "Sample|SampleId|uniqueidentifier|16|0","Sample|Label|nvarchar|200|0","Sample|Description|nvarchar|1000|0"];
        Equal(columns,await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(t.name,'|',c.name,'|',TYPE_NAME(c.system_type_id),'|',c.max_length,'|',c.is_nullable) FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('portfolio')",transaction:tx,cancellationToken:token)),"columns");
        Equal(["Policy","Wallet","Revision","Receipt","Sample"],await c.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID('portfolio')",transaction:tx,cancellationToken:token)),"tables");
        Equal(ExpectedChecks(),(await c.QueryAsync<(string Table,string Definition)>(new CommandDefinition("SELECT OBJECT_NAME(parent_object_id),definition FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('portfolio')",transaction:tx,cancellationToken:token))).Select(r=>r.Table+"|"+CanonicalCheck(r.Definition)),"check constraints");
        // The runtime deliberately cannot see Identity's table catalog. Full external target
        // validation belongs to the migration boundary; retain its exact metadata privileges.
        var foreignExpected=new List<string>{"Revision|WalletId|portfolio.Wallet|WalletId","Receipt|WalletId|portfolio.Wallet|WalletId"};
        if(includeIdentityTargets) foreignExpected.AddRange(["Wallet|OwnerId|identity.AspNetUsers|Id","Revision|ActorId|identity.AspNetUsers|Id","Receipt|OwnerId|identity.AspNetUsers|Id"]);
        Equal(foreignExpected,
            await c.QueryAsync<string>(new CommandDefinition("""
                SELECT CONCAT(OBJECT_NAME(f.parent_object_id),'|',COL_NAME(fc.parent_object_id,fc.parent_column_id),'|',OBJECT_SCHEMA_NAME(f.referenced_object_id),'.',OBJECT_NAME(f.referenced_object_id),'|',COL_NAME(fc.referenced_object_id,fc.referenced_column_id))
                FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id WHERE f.schema_id=SCHEMA_ID('portfolio')
                  AND (@includeIdentityTargets=1 OR f.name NOT IN('FK_PortfolioOwner','FK_PortfolioRevisionActor','FK_PortfolioReceiptOwner'))
                """,new{includeIdentityTargets},transaction:tx,cancellationToken:token)),"foreign key targets");
        Equal(["FK_PortfolioOwner|Wallet|OwnerId|1","FK_PortfolioRevisionActor|Revision|ActorId|1","FK_PortfolioReceiptOwner|Receipt|OwnerId|1"],
            await c.QueryAsync<string>(new CommandDefinition("""
                SELECT CONCAT(f.name,'|',OBJECT_NAME(f.parent_object_id),'|',COL_NAME(fc.parent_object_id,fc.parent_column_id),'|',fc.referenced_column_id)
                FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id WHERE f.schema_id=SCHEMA_ID('portfolio') AND f.name IN('FK_PortfolioOwner','FK_PortfolioRevisionActor','FK_PortfolioReceiptOwner')
                """,transaction:tx,cancellationToken:token)),"retained owner keys");
        Equal(["Policy|1|1|CLUSTERED|PolicyId:1:0:0","Wallet|1|1|CLUSTERED|WalletId:1:0:0","Wallet|1|0|NONCLUSTERED|OwnerId:1:0:0,Source:2:0:0,Network:3:0:0,Address:4:0:0","Revision|1|1|CLUSTERED|WalletId:1:0:0,Version:2:0:0","Receipt|1|1|CLUSTERED|OwnerId:1:0:0,OperationId:2:0:0","Sample|1|1|CLUSTERED|SampleId:1:0:0"],
            await c.QueryAsync<string>(new CommandDefinition("""
                SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT,'|',i.is_unique,'|',i.is_primary_key,'|',i.type_desc COLLATE DATABASE_DEFAULT,'|',
                  (SELECT STRING_AGG(CONVERT(nvarchar(max),CONCAT(c.name,':',ic.key_ordinal,':',ic.is_descending_key,':',ic.is_included_column)),',') WITHIN GROUP(ORDER BY ic.index_column_id)
                   FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id))
                FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('portfolio') AND i.index_id>0 AND i.has_filter=0
                """,transaction:tx,cancellationToken:token)),"unique keys and indexes");
        var ordinals=new Dictionary<string,int>();
        Equal(columns.Select(row=>{var parts=row.Split('|');ordinals.TryGetValue(parts[0],out var n);ordinals[parts[0]]=++n;return $"{parts[0]}|{parts[1]}|{n}";}),
            await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(t.name,'|',c.name,'|',c.column_id) FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id WHERE t.schema_id=SCHEMA_ID('portfolio')",transaction:tx,cancellationToken:token)),"column order");
        if (!webRuntime) Equal(["AvklarePortfolioRuntime|OBJECT_OR_COLUMN|portfolio.ReadPortfolio|EXECUTE|GRANT|0","AvklarePortfolioRuntime|OBJECT_OR_COLUMN|portfolio.Mutate|EXECUTE|GRANT|0","AvklarePortfolioRuntime|SCHEMA|portfolio|VIEW DEFINITION|GRANT|0"],
            await c.QueryAsync<string>(new CommandDefinition("""
                SELECT CONCAT(USER_NAME(grantee_principal_id),'|',class_desc,'|',CASE WHEN class=3 THEN SCHEMA_NAME(major_id) ELSE CONCAT(OBJECT_SCHEMA_NAME(major_id),'.',OBJECT_NAME(major_id)) END,'|',permission_name,'|',state_desc,'|',minor_id)
                FROM sys.database_permissions WHERE (@version<29 OR grantee_principal_id<>ISNULL(USER_ID('AvklareWebRuntime'),-1)) AND ((class=3 AND major_id=SCHEMA_ID('portfolio')) OR (class=1 AND OBJECT_SCHEMA_NAME(major_id)='portfolio'))
                """,new{version},transaction:tx,cancellationToken:token)),"schema permissions");
        var roleGrants=new List<string>{"OBJECT_OR_COLUMN|portfolio.ReadPortfolio|EXECUTE|GRANT|dbo|0","OBJECT_OR_COLUMN|portfolio.Mutate|EXECUTE|GRANT|dbo|0","SCHEMA|portfolio|VIEW DEFINITION|GRANT|dbo|0"};
        if(await c.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT OBJECT_ID('dbo.AvklareDeploymentRelease')",transaction:tx,cancellationToken:token)) is not null)
            roleGrants.Add("OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease|SELECT|GRANT|dbo|0");
        if (!webRuntime) Equal(roleGrants,await c.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(class_desc,'|',CASE WHEN class=3 THEN SCHEMA_NAME(major_id) WHEN class=1 THEN CONCAT(OBJECT_SCHEMA_NAME(major_id),'.',OBJECT_NAME(major_id)) ELSE CONVERT(varchar(12),major_id) END,'|',permission_name,'|',state_desc,'|',USER_NAME(grantor_principal_id),'|',minor_id)
            FROM sys.database_permissions WHERE grantee_principal_id=USER_ID('AvklarePortfolioRuntime')
            """,transaction:tx,cancellationToken:token)),"complete role permissions");
        if(await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('portfolio') AND type NOT IN('U','P','FN','PK','F','C','UQ') AND NOT(@version>=25 AND type='TR' AND name='ManagedCapacity' AND parent_object_id=OBJECT_ID('portfolio.Wallet')))+
             (SELECT COUNT(*) FROM sys.schemas WHERE name='portfolio' AND principal_id<>USER_ID('dbo'))+
             (SELECT COUNT(*) FROM sys.objects WHERE schema_id=SCHEMA_ID('portfolio') AND principal_id IS NOT NULL)+
             (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('portfolio') AND (temporal_type<>0 OR is_memory_optimized=1))+
             (SELECT COUNT(*) FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('portfolio') AND (is_disabled=1 OR is_not_trusted=1))+
             (SELECT COUNT(*) FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('portfolio') AND (is_disabled=1 OR is_not_trusted=1 OR delete_referential_action<>0 OR update_referential_action<>0))+
             (SELECT COUNT(*) FROM sys.indexes WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('portfolio')) AND (is_disabled=1 OR ignore_dup_key=1 OR is_hypothetical=1))+
             (SELECT COUNT(*) FROM sys.columns WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('portfolio')) AND (is_identity=1 OR is_computed=1 OR is_sparse=1 OR system_type_id<>user_type_id))
             +(SELECT COUNT(*) FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id WHERE t.schema_id=SCHEMA_ID('portfolio') AND
                ((c.collation_name IS NOT NULL AND c.collation_name COLLATE DATABASE_DEFAULT<>CASE WHEN t.name='Wallet' AND c.name IN('Source','Network','Address') THEN 'Latin1_General_100_BIN2' ELSE CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation')) END COLLATE DATABASE_DEFAULT)
                 OR c.scale<>CASE WHEN TYPE_NAME(c.system_type_id)='datetime2' THEN 7 ELSE 0 END))
            """,new{version},transaction:tx,cancellationToken:token))!=0) throw new InvalidOperationException("Unexpected portfolio catalog settings.");
        if(await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('portfolio')",transaction:tx,cancellationToken:token))!=5 ||
            await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM sys.indexes WHERE object_id IN(SELECT object_id FROM sys.tables WHERE schema_id=SCHEMA_ID('portfolio')) AND index_id>0",transaction:tx,cancellationToken:token))!=6)
            throw new InvalidOperationException("Portfolio key contract differs.");
        if (!webRuntime) Equal(["AvklarePortfolioRuntime|dbo"],await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(name,'|',USER_NAME(owning_principal_id)) FROM sys.database_principals WHERE name='AvklarePortfolioRuntime' AND type='R' AND is_fixed_role=0",transaction:tx,cancellationToken:token)),"role");
        if(await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM sys.database_role_members e JOIN sys.database_principals m ON m.principal_id=e.member_principal_id WHERE e.member_principal_id=USER_ID('AvklarePortfolioRuntime') OR (e.role_principal_id=USER_ID('AvklarePortfolioRuntime') AND m.type='R')",transaction:tx,cancellationToken:token))!=0)
            throw new InvalidOperationException("Portfolio role nesting is forbidden.");
    }
    public static async Task ValidateRuntimeAsync(SqlConnection c,CancellationToken token,int version=21)
    {
        Equal(["public",RuntimeRole],await c.QueryAsync<string>(new CommandDefinition("SELECT name FROM sys.user_token WHERE type IN('ROLE','DATABASE ROLE','APPLICATION ROLE')",cancellationToken:token)),"runtime roles");
        if(await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY' AND name NOT IN(USER_NAME() COLLATE DATABASE_DEFAULT,'public','AvklarePortfolioRuntime'))+
             (SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND NOT(class=0 AND state='G' AND permission_name='CONNECT'))+
             (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
             (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
             (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN(SELECT principal_id FROM sys.user_token))
            """,cancellationToken:token))!=0) throw new InvalidOperationException("Unapproved portfolio principal authority.");
        var db=await c.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')",cancellationToken:token));
        if(!db.Contains("CONNECT") || db.Except(["CONNECT","VIEW ANY COLUMN ENCRYPTION KEY DEFINITION","VIEW ANY COLUMN MASTER KEY DEFINITION"]).Any()) throw new InvalidOperationException("Unapproved portfolio database authority.");
        await ValidateSchemaAsync(c,token:token,includeIdentityTargets:false,version:version);
        var objects=await c.QueryAsync<(string Schema,string Name)>(new CommandDefinition("SELECT SCHEMA_NAME(schema_id),name FROM sys.objects WHERE is_ms_shipped=0 AND type IN('U','P','V','FN','IF','TF')",cancellationToken:token));
        foreach(var obj in objects)
        {
            var allowed=new List<string>{"VIEW DEFINITION","VIEW SECURITY DEFINITION","VIEW PERFORMANCE DEFINITION"};
            if(obj.Schema=="portfolio" && obj.Name is "ReadPortfolio" or "Mutate") allowed.Add("EXECUTE");
            if(obj.Schema=="dbo" && obj.Name=="AvklareDeploymentRelease") allowed.Add("SELECT");
            if((await c.QueryAsync<string>(new CommandDefinition("SELECT permission_name FROM sys.fn_my_permissions(@name,'OBJECT')",new{name=$"[{obj.Schema}].[{obj.Name}]"},cancellationToken:token))).Except(allowed).Any())
                throw new InvalidOperationException("Unapproved effective portfolio privilege.");
        }
        Equal(["AvklarePortfolioRuntime|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease|SELECT","AvklarePortfolioRuntime|OBJECT_OR_COLUMN|portfolio.ReadPortfolio|EXECUTE","AvklarePortfolioRuntime|OBJECT_OR_COLUMN|portfolio.Mutate|EXECUTE","AvklarePortfolioRuntime|SCHEMA|portfolio|VIEW DEFINITION"],
            await c.QueryAsync<string>(new CommandDefinition("SELECT CONCAT(USER_NAME(grantee_principal_id),'|',class_desc,'|',CASE WHEN class=3 THEN SCHEMA_NAME(major_id) ELSE CONCAT(OBJECT_SCHEMA_NAME(major_id),'.',OBJECT_NAME(major_id)) END,'|',permission_name) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID('AvklarePortfolioRuntime') AND state='G' AND minor_id=0",cancellationToken:token)),"runtime grants");
    }
}
