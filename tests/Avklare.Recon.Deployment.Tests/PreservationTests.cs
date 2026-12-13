using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Data;
using Dapper;
using Xunit;
using Xunit.Abstractions;

namespace Avklare.Recon.Deployment.Tests;

public sealed class PreservationTests(ITestOutputHelper output)
{
    [DeploymentSqlFact]
    public async Task PreserveExistingTestDatabaseRows()
    {
        var directory = Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_VALIDATION_OUTPUT")
            ?? throw new InvalidOperationException("Explicit local validation artifact directory required.");
        var before = Environment.GetEnvironmentVariable("AVKLARE_MISSION014_PRESERVATION_PHASE") == "Before";
        var path = Path.Combine(directory, "test-database-before.json");
        var database = new CaptureDatabase(Environment.GetEnvironmentVariable(CaptureDatabase.TestConfiguration)!);
        await using var connection = await database.OpenAsync();
        var tables = (await connection.QueryAsync<Table>("""
            SELECT s.name SchemaName,t.name TableName FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            WHERE s.name IN ('capture','statement','verification','binding') ORDER BY s.name,t.name
            """)).ToArray();
        var rows = new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            var columns = (await connection.QueryAsync<string>("""
                SELECT c.name FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.is_primary_key=1 AND i.object_id=OBJECT_ID(@name) ORDER BY ic.key_ordinal
                """, new { name = table.SchemaName + "." + table.TableName })).ToArray();
            Assert.NotEmpty(columns);
            // Identifiers come only from the verified database catalog, and are quoted.
            var name = "[" + table.SchemaName.Replace("]", "]]") + "].[" + table.TableName.Replace("]", "]]") + "]";
            using var json = JsonDocument.Parse(await connection.QuerySingleAsync<string>(
                $"SELECT COALESCE((SELECT * FROM {name} FOR JSON PATH,INCLUDE_NULL_VALUES),N'[]')"));
            foreach (var row in json.RootElement.EnumerateArray())
            {
                var key = name + "|" + string.Join('|', columns.Select(c => row.GetProperty(c).GetRawText()));
                rows.Add(key, Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(row.GetRawText()))));
            }
        }
        if (before)
        {
            Assert.False(File.Exists(path), "Never overwrite a retained pre-validation database baseline.");
            File.WriteAllText(path, JsonSerializer.Serialize(rows,new JsonSerializerOptions { WriteIndented=true }));
        }
        else
        {
            var original = JsonSerializer.Deserialize<SortedDictionary<string,string>>(File.ReadAllText(path))!;
            foreach (var (key,hash) in original)
            {
                Assert.True(rows.TryGetValue(key,out var current),"Missing prior row: " + key);
                Assert.Equal(hash,current);
            }
            File.WriteAllText(Path.Combine(directory,"test-database-integrity.json"),JsonSerializer.Serialize(new {
                baselineRows=original.Count,currentRows=rows.Count,missing=0,changed=0 }));
        }
        output.WriteLine($"Verified ALGIEBA.AvklareRecon_Test using unchanged guard; {(before ? "inventoried" : "verified preserved")} {rows.Count} current rows across {tables.Length} tables, including complete statement/artifact/evidence row hashes.");
    }
    private sealed record Table(string SchemaName,string TableName);
}
