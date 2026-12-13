using System.Text.RegularExpressions;
using Avklare.Recon.Data;
using Avklare.Recon.Migrations;
using Xunit;

namespace Avklare.Recon.Deployment.Tests;

public sealed class SecurityContractTests
{
    [Fact]
    public void SourceContractsReproduceEveryHistoricalPermissionWithoutDatabaseBaselining()
    {
        var source=new HashSet<string>(StringComparer.Ordinal);
        var manifest=new MigrationManifest();
        foreach (var resource in manifest.Resources.Take(manifest.ScriptCount(17)))
        {
            var text=MigrationManifest.Decode(manifest.Bytes(resource));
            foreach (Match m in Regex.Matches(text,@"^(GRANT|DENY)\s+(.+?)\s+ON\s+(SCHEMA::|TYPE::)?([\w.]+)\s+TO\s+([\w,\s]+);",RegexOptions.Multiline|RegexOptions.IgnoreCase))
            {
                var kind=m.Groups[3].Value switch { "SCHEMA::"=>"SCHEMA", "TYPE::"=>"TYPE", _=>"OBJECT_OR_COLUMN" };
                foreach (var permission in m.Groups[2].Value.Split(','))
                    foreach (var role in m.Groups[5].Value.Split(','))
                        source.Add($"{role.Trim()}|{kind}|{m.Groups[4].Value}||{permission.Trim()}|{(m.Groups[1].Value=="GRANT" ? "GRANT" : "DENY")}|dbo");
            }
            if (resource.Ordinal==16) Assert.Equal(DeploymentSecurity.ExpectedPermissions(15),source.Order(StringComparer.Ordinal));
        }
        source.Add("AvklareDiagnosticRuntime|DATABASE|||VIEW DEFINITION|GRANT|dbo");
        Assert.Equal(DeploymentSecurity.ExpectedPermissions(17),source.Order(StringComparer.Ordinal));
        Assert.Equal(DeploymentSecurity.V15ReleaseHash,manifest.ReleaseHash(15));
        Assert.NotEqual(manifest.ReleaseHash(15),manifest.ReleaseHash(16));
    }

    [Fact]
    public void DiagnosticContractDoesNotGrantFinancialDmlDdlOrFixtureAuthority()
    {
        var permissions=DeploymentSecurity.ExpectedPermissions(16).Where(p=>p.StartsWith(DeploymentSecurity.DiagnosticRole+"|",StringComparison.Ordinal)).ToArray();
        var granted=permissions.Where(p=>p.Contains("|GRANT|",StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(granted,p=>new[] { "INSERT","UPDATE","DELETE","CONTROL","ALTER","TAKE OWNERSHIP","IMPERSONATE" }.Any(v=>p.Contains("|"+v+"|",StringComparison.Ordinal)));
        Assert.DoesNotContain(granted,p=>p.Contains("binding.IssueFixture",StringComparison.Ordinal) || p.Contains("binding.PublishCore",StringComparison.Ordinal) || p.Contains("statement.",StringComparison.Ordinal));
        Assert.Contains("AvklareDiagnosticRuntime|OBJECT_OR_COLUMN|binding.IssueFixture||EXECUTE|DENY|dbo",permissions);
        Assert.Contains("AvklareDiagnosticRuntime|SCHEMA|statement||EXECUTE|DENY|dbo",permissions);
        Assert.NotEqual(DeploymentSecurity.ContractHash(15),DeploymentSecurity.ContractHash(16));
    }
}
