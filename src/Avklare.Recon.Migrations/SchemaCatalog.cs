using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Avklare.Recon.Data;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Migrations;

public sealed record SchemaInventory(SortedDictionary<string, string> Sections)
{
    public string Hash => MigrationManifest.Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Sections)));

    public string EquivalenceSection(string section)
    {
        if (section != "modules") return Sections[section];
        var modules = JsonNode.Parse(Sections[section])!.AsArray();
        // Batch clients differ in whitespace before/after a module definition. Never normalize its body.
        foreach (var module in modules)
            module!["definition"] = module["definition"]!.GetValue<string>().Trim(' ', '\t', '\r', '\n');
        return modules.ToJsonString();
    }
}

// Compare semantic catalog data, not database-local IDs or system-generated constraint names.
public static class SchemaCatalog
{
    public static async Task<SchemaInventory> ReadAsync(SqlConnection connection, SqlTransaction? transaction = null,
        CancellationToken token = default)
    {
        await DeploymentSecurity.RequireVisibilityAsync(connection, transaction, token);
        var sections = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, sql) in Queries)
            sections.Add(name, await connection.QuerySingleAsync<string>(new CommandDefinition($"SELECT ({sql})",
                transaction: transaction, cancellationToken: token)));
        return new(sections);
    }

    public static async Task<SchemaInventory> ReadApplicationAsync(SqlConnection connection, SqlTransaction? transaction = null,
        CancellationToken token = default)
    {
        var inventory = await ReadAsync(connection,transaction,token);
        var permissions = JsonNode.Parse(inventory.Sections["permissions"])!.AsArray();
        var financial = new JsonArray(permissions.Where(p => p!["principal"]!.GetValue<string>() != DeploymentSecurity.DiagnosticRole)
            .Select(p => p!.DeepClone()).ToArray());
        inventory.Sections["permissions"] = financial.ToJsonString();
        return inventory;
    }

    private const string Schemas = "('capture','statement','verification','binding')";
    private static readonly (string Name, string Sql)[] Queries =
    [
        ("schemas", $"""
            SELECT s.name,USER_NAME(s.principal_id) owner FROM sys.schemas s
            WHERE s.name IN {Schemas} ORDER BY s.name FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("columns", $"""
            SELECT s.name [schema],t.name [table],c.column_id ordinal,c.name,ty.name [type],
                SCHEMA_NAME(ty.schema_id) typeSchema,c.max_length,c.precision,c.scale,c.collation_name,
                c.is_nullable,c.is_identity,c.is_computed,c.is_rowguidcol,c.is_sparse,
                CONVERT(nvarchar(128),ic.seed_value) identitySeed,CONVERT(nvarchar(128),ic.increment_value) identityIncrement,
                cc.definition computedDefinition,cc.is_persisted
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.columns c ON c.object_id=t.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id=c.object_id AND ic.column_id=c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id=c.object_id AND cc.column_id=c.column_id
            WHERE s.name IN {Schemas} ORDER BY s.name,t.name,c.column_id FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("indexes", $"""
            SELECT s.name [schema],t.name [table],CASE WHEN k.is_system_named=1 THEN NULL ELSE i.name END name,
                i.type_desc,i.is_unique,i.is_primary_key,i.is_unique_constraint,i.is_disabled,i.has_filter,i.filter_definition,
                JSON_QUERY(cols.doc) columns
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.indexes i ON i.object_id=t.object_id
            LEFT JOIN sys.key_constraints k ON k.parent_object_id=t.object_id AND k.unique_index_id=i.index_id
            CROSS APPLY(SELECT c.name,ic.key_ordinal,ic.is_descending_key,ic.is_included_column
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE ic.object_id=t.object_id AND ic.index_id=i.index_id ORDER BY ic.index_column_id
                FOR JSON PATH) cols(doc)
            WHERE s.name IN {Schemas} AND i.index_id>0
            ORDER BY s.name,t.name,i.is_primary_key,i.is_unique_constraint,cols.doc FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("checks", $"""
            SELECT s.name [schema],t.name [table],CASE WHEN c.is_system_named=1 THEN NULL ELSE c.name END name,
                COL_NAME(c.parent_object_id,c.parent_column_id) [column],c.definition,c.is_disabled,c.is_not_trusted,c.is_not_for_replication
            FROM sys.check_constraints c JOIN sys.tables t ON t.object_id=c.parent_object_id JOIN sys.schemas s ON s.schema_id=t.schema_id
            WHERE s.name IN {Schemas} ORDER BY s.name,t.name,c.definition FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("defaults", $"""
            SELECT s.name [schema],t.name [table],COL_NAME(c.parent_object_id,c.parent_column_id) [column],
                CASE WHEN c.is_system_named=1 THEN NULL ELSE c.name END name,c.definition
            FROM sys.default_constraints c JOIN sys.tables t ON t.object_id=c.parent_object_id JOIN sys.schemas s ON s.schema_id=t.schema_id
            WHERE s.name IN {Schemas} ORDER BY s.name,t.name,c.parent_column_id FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("foreignKeys", $"""
            SELECT s.name [schema],t.name [table],CASE WHEN f.is_system_named=1 THEN NULL ELSE f.name END name,
                rs.name referencedSchema,rt.name referencedTable,f.delete_referential_action_desc,f.update_referential_action_desc,
                f.is_disabled,f.is_not_trusted,f.is_not_for_replication,JSON_QUERY(cols.doc) columns
            FROM sys.foreign_keys f JOIN sys.tables t ON t.object_id=f.parent_object_id JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.tables rt ON rt.object_id=f.referenced_object_id JOIN sys.schemas rs ON rs.schema_id=rt.schema_id
            CROSS APPLY(SELECT COL_NAME(fc.parent_object_id,fc.parent_column_id) parentColumn,
                COL_NAME(fc.referenced_object_id,fc.referenced_column_id) referencedColumn
                FROM sys.foreign_key_columns fc WHERE fc.constraint_object_id=f.object_id ORDER BY fc.constraint_column_id
                FOR JSON PATH) cols(doc)
            WHERE s.name IN {Schemas} ORDER BY s.name,t.name,rs.name,rt.name,cols.doc FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("tableTypes", $"""
            SELECT s.name [schema],tt.name,JSON_QUERY(cols.doc) columns,JSON_QUERY(keys.doc) keys
            FROM sys.table_types tt JOIN sys.schemas s ON s.schema_id=tt.schema_id
            CROSS APPLY(SELECT c.column_id,c.name,ty.name [type],c.max_length,c.precision,c.scale,c.collation_name,c.is_nullable
                FROM sys.columns c JOIN sys.types ty ON ty.user_type_id=c.user_type_id WHERE c.object_id=tt.type_table_object_id
                ORDER BY c.column_id FOR JSON PATH,INCLUDE_NULL_VALUES) cols(doc)
            CROSS APPLY(SELECT i.is_primary_key,i.is_unique,i.type_desc,JSON_QUERY((SELECT c.name,ic.key_ordinal,ic.is_descending_key
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id ORDER BY ic.index_column_id FOR JSON PATH)) columns
                FROM sys.indexes i WHERE i.object_id=tt.type_table_object_id AND i.index_id>0 ORDER BY i.index_id FOR JSON PATH) keys(doc)
            WHERE s.name IN {Schemas} ORDER BY s.name,tt.name FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("modules", $"""
            SELECT s.name [schema],o.name,o.type_desc,USER_NAME(o.principal_id) explicitOwner,
                REPLACE(m.definition,CHAR(13)+CHAR(10),CHAR(10)) definition,m.uses_ansi_nulls,m.uses_quoted_identifier,
                m.is_schema_bound,m.execute_as_principal_id,tr.is_disabled,tr.is_instead_of_trigger,
                OBJECT_NAME(tr.parent_id) triggerParent
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id JOIN sys.sql_modules m ON m.object_id=o.object_id
            LEFT JOIN sys.triggers tr ON tr.object_id=o.object_id
            WHERE s.name IN {Schemas} ORDER BY s.name,o.name FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("permissions", $"""
            SELECT grantee.name principal,grantor.name grantor,p.state_desc,p.permission_name,p.class_desc,
                CASE p.class WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) WHEN 3 THEN SCHEMA_NAME(p.major_id)
                    WHEN 6 THEN SCHEMA_NAME(ty.schema_id) END [schema],
                CASE p.class WHEN 1 THEN OBJECT_NAME(p.major_id) WHEN 6 THEN ty.name END securable,
                CASE WHEN p.class=1 AND p.minor_id>0 THEN COL_NAME(p.major_id,p.minor_id) END [column]
            FROM sys.database_permissions p JOIN sys.database_principals grantee ON grantee.principal_id=p.grantee_principal_id
            JOIN sys.database_principals grantor ON grantor.principal_id=p.grantor_principal_id
            LEFT JOIN sys.types ty ON p.class=6 AND ty.user_type_id=p.major_id
            WHERE (p.class=1 AND OBJECT_SCHEMA_NAME(p.major_id) IN {Schemas}) OR
                (p.class=3 AND SCHEMA_NAME(p.major_id) IN {Schemas}) OR (p.class=6 AND SCHEMA_NAME(ty.schema_id) IN {Schemas})
            ORDER BY principal,p.class_desc,[schema],securable,[column],p.permission_name,p.state_desc FOR JSON PATH,INCLUDE_NULL_VALUES
            """),
        ("roles", """
            SELECT name,USER_NAME(owning_principal_id) owner FROM sys.database_principals
            WHERE name IN ('AvklareCaptureRuntime','AvklareStatementRuntime','AvklareVerificationRuntime','AvklareBindingRuntime')
            ORDER BY name FOR JSON PATH,INCLUDE_NULL_VALUES
            """)
    ];
}
