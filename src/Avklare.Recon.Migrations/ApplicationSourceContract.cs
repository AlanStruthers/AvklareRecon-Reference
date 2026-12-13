using System.Text.Json;
using System.Text.RegularExpressions;
using Avklare.Recon.Data;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Migrations;

// Independently reconstruct the final application module definitions from pinned SQL source,
// rather than treating the database's saved CatalogHash as authorization for its current state.
public static class ApplicationSourceContract
{
    public static async Task ValidateAsync(SqlConnection connection,MigrationManifest manifest,int version,
        SqlTransaction? transaction,CancellationToken token)
    {
        var expected=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var resource in manifest.Resources.Take(manifest.ScriptCount(version)))
        {
            if (resource.Ordinal is 0 or 16 or 17) continue;
            foreach (var batch in Regex.Split(MigrationManifest.Decode(manifest.Bytes(resource)),@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))
            {
                var module=Regex.Match(batch,@"(?im)^\s*(?:CREATE|ALTER)\s+(?:PROCEDURE|FUNCTION|TRIGGER)\s+((?:capture|statement|verification|binding)\.\w+)");
                if (module.Success) expected[module.Groups[1].Value]=CanonicalModule(batch);
            }
        }
        var inventory=await SchemaCatalog.ReadAsync(connection,transaction,token);
        using var json=JsonDocument.Parse(inventory.Sections["modules"]);
        var actual=json.RootElement.EnumerateArray().ToDictionary(m=>m.GetProperty("schema").GetString()+"."+m.GetProperty("name").GetString(),StringComparer.Ordinal);
        if (!expected.Keys.Order(StringComparer.Ordinal).SequenceEqual(actual.Keys.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("Application module inventory differs from pinned source.");
        foreach (var (name,definition) in expected)
        {
            var row=actual[name];
            if (row.GetProperty("definition").ValueKind!=JsonValueKind.String ||
                CanonicalModule(row.GetProperty("definition").GetString()!)!=definition ||
                !row.GetProperty("uses_ansi_nulls").GetBoolean() || !row.GetProperty("uses_quoted_identifier").GetBoolean() ||
                row.GetProperty("is_disabled").ValueKind==JsonValueKind.True ||
                row.GetProperty("execute_as_principal_id").ValueKind!=JsonValueKind.Null ||
                row.GetProperty("explicitOwner").ValueKind!=JsonValueKind.Null)
                throw new InvalidOperationException("Application module body/settings differ from pinned source: "+name);
        }
        if (version>=15 && (await SchemaCatalog.ReadApplicationAsync(connection,transaction,token)).Hash!=DeploymentSecurity.ReviewedV15ApplicationHash)
            throw new InvalidOperationException("Application state differs from the independently retained reviewed v15 catalog expectation.");
    }

    // SQL Server stores ALTERed module definitions with CREATE. Canonicalize only the
    // declaration verb and outer batch whitespace; never normalize the financial body.
    private static string CanonicalModule(string definition) => new Regex(
        @"^(\s*)ALTER(\s+(?:PROCEDURE|FUNCTION|TRIGGER)\b)",RegexOptions.Multiline|RegexOptions.IgnoreCase)
        .Replace(definition.Trim(' ','\t','\r','\n'),"${1}CREATE${2}",1);
}
