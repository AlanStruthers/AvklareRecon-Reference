using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

internal static class WebRuntimeSecurity
{
    public const string Role = "AvklareWebRuntime";
    public const int Release = 29;
    private static readonly (string Scope, string Name, string Permission)[] Grants =
        Regex.Matches(Source,
                @"GRANT (.+?) ON (SCHEMA::)?([\w.\[\]]+) TO AvklareWebRuntime;")
            .SelectMany(grant => grant.Groups[1].Value.Split(',').Select(permission =>
                (grant.Groups[2].Success ? "SCHEMA" : "OBJECT_OR_COLUMN",
                    grant.Groups[3].Value.Replace("[", "").Replace("]", ""), permission.Trim())))
            .ToArray();

    private static string Source
    {
        get
        {
            using var stream = typeof(WebRuntimeSecurity).Assembly.GetManifestResourceStream(
                "Avklare.Recon.Data.Migrations.028_WebRuntime.sql")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    public const string ReleasePermission = Role + "|OBJECT_OR_COLUMN|dbo.AvklareDeploymentRelease||SELECT|GRANT|dbo";

    public static async Task ValidateRoleAsync(SqlConnection connection, IDbTransaction? transaction, CancellationToken token)
    {
        var actual = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(class_desc,'|',CASE WHEN class=3 THEN SCHEMA_NAME(major_id)
                WHEN class=1 THEN CONCAT(OBJECT_SCHEMA_NAME(major_id),'.',OBJECT_NAME(major_id)) END,
                '|',permission_name,'|',state_desc,'|',USER_NAME(grantor_principal_id),'|',minor_id)
            FROM sys.database_permissions WHERE grantee_principal_id=USER_ID(@role)
            """, new { role = Role }, transaction, cancellationToken: token));
        var expected = Grants.Select(grant => $"{grant.Scope}|{grant.Name}|{grant.Permission}|GRANT|dbo|0");
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidOperationException("Unexpected Web runtime role grants.");
        if (await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT (SELECT COUNT(*) FROM sys.database_principals
                WHERE name=@role AND type='R' AND is_fixed_role=0 AND owning_principal_id=USER_ID('dbo'))
                -(SELECT COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals p ON p.principal_id=m.member_principal_id
                  WHERE m.member_principal_id=USER_ID(@role) OR (m.role_principal_id=USER_ID(@role) AND p.type='R'))
            """, new { role = Role }, transaction, cancellationToken: token)) != 1)
            throw new InvalidOperationException("Unexpected Web runtime role ownership or nesting.");
    }

    public static async Task ValidateRuntimeAsync(SqlConnection connection, CancellationToken token)
    {
        await ValidateRoleAsync(connection, null, token);
        var roles = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT name FROM sys.user_token WHERE type IN ('ROLE','DATABASE ROLE','APPLICATION ROLE')
            """, cancellationToken: token));
        if (!roles.Order(StringComparer.Ordinal).SequenceEqual(new[] { Role, "public" }, StringComparer.Ordinal) ||
            await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM sys.user_token WHERE usage='GRANT OR DENY' AND name NOT IN(USER_NAME() COLLATE DATABASE_DEFAULT,'public',@role))+
                    (SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id=USER_ID() AND NOT(class=0 AND state='G' AND permission_name='CONNECT'))+
                    (SELECT COUNT(*) FROM sys.schemas WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
                    (SELECT COUNT(*) FROM sys.objects WHERE principal_id IN(SELECT principal_id FROM sys.user_token))+
                    (SELECT COUNT(*) FROM sys.database_principals WHERE owning_principal_id IN(SELECT principal_id FROM sys.user_token))
                """, new { role = Role }, cancellationToken: token)) != 0)
            throw new InvalidOperationException("The SQL login must have only the restricted Web runtime role.");

        var database = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT permission_name FROM sys.fn_my_permissions(NULL,'DATABASE')", cancellationToken: token));
        if (!database.Contains("CONNECT") || database.Except(
            ["CONNECT", "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION", "VIEW ANY COLUMN MASTER KEY DEFINITION"]).Any())
            throw new InvalidOperationException("Unexpected Web runtime database permissions.");

        var schemaPermissions = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT CONCAT(s.name COLLATE DATABASE_DEFAULT,'|',p.permission_name COLLATE DATABASE_DEFAULT)
            FROM sys.schemas s CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.name),'SCHEMA') p
            WHERE s.name NOT IN ('sys','INFORMATION_SCHEMA')
              AND p.permission_name NOT IN ('VIEW SECURITY DEFINITION','VIEW PERFORMANCE DEFINITION')
            """, cancellationToken: token));
        if (!schemaPermissions.Order(StringComparer.Ordinal).SequenceEqual(
            ["identity|VIEW DEFINITION", "opening|VIEW DEFINITION", "portfolio|VIEW DEFINITION"], StringComparer.Ordinal))
            throw new InvalidOperationException("Unexpected effective Web runtime schema permissions.");

        var objects = await connection.QueryAsync<(string Schema, string Name)>(new CommandDefinition("""
            SELECT SCHEMA_NAME(schema_id), name FROM sys.objects
            WHERE is_ms_shipped=0 AND type IN ('U','V','P','PC','FN','IF','TF','SN','FS','FT','AF','SO')
            """, cancellationToken: token));
        foreach (var item in objects)
        {
            var name = item.Schema + "." + item.Name;
            var allowed = Grants.Where(grant => grant.Scope == "OBJECT_OR_COLUMN" && grant.Name == name)
                .Select(grant => grant.Permission).ToArray();
            var permissions = await connection.QueryAsync<string>(new CommandDefinition("""
                SELECT permission_name FROM sys.fn_my_permissions(QUOTENAME(@Schema)+'.'+QUOTENAME(@Name),'OBJECT')
                WHERE permission_name NOT IN ('VIEW DEFINITION','VIEW SECURITY DEFINITION','VIEW PERFORMANCE DEFINITION')
                """, new { item.Schema, item.Name }, cancellationToken: token));
            if (!permissions.Distinct().Order(StringComparer.Ordinal).SequenceEqual(allowed.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidOperationException("Unexpected effective Web runtime object permissions.");
        }
    }
}
