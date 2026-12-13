using System.Text.Json;
using System.Text.Json.Serialization;
using Avklare.Recon.Data;
using Avklare.Recon.Migrations;

try
{
    const int currentVersion = 30;
    var manifest = new MigrationManifest();
    if (args is ["describe"])
    {
        Console.WriteLine(JsonSerializer.Serialize(new { stream = DeploymentAuthorization.CuratedStream,
            version = currentVersion, releaseHash = manifest.ReleaseHash(currentVersion), securityContractHash = DeploymentSecurity.ContractHash(currentVersion),
            legacyReleases = new[] { new { version=14,releaseHash=manifest.ReleaseHash(14) },
                new { version=15,releaseHash=manifest.ReleaseHash(15) },new { version=16,releaseHash=manifest.ReleaseHash(16) },new { version=17,releaseHash=manifest.ReleaseHash(17) } }, resources = manifest.Resources },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    if (args is not ["initialize"] and not ["upgrade"])
        throw new ArgumentException("Use describe, initialize or upgrade. No automatic database creation or migration.");
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    options.Converters.Add(new JsonStringEnumConverter());
    var auth = JsonSerializer.Deserialize<DeploymentAuthorization>(
        Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_AUTHORIZATION") ?? "", options)
        ?? throw new ArgumentException("Explicit deployment authorization is required.");
    if (auth.Version != currentVersion || auth.Operation.ToString().ToLowerInvariant() != args[0])
        throw new ArgumentException("Command does not match the independently configured authorization.");
    var db = new DeploymentDatabase(Environment.GetEnvironmentVariable("AVKLARE_DEPLOYMENT_SQL") ?? "", auth);
    var result = await new MigrationRunner(db).RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception ex)
{
    // Never emit SQL connection strings, credentials or provider exception text.
    Console.Error.WriteLine("Deployment migration refused or failed (" + ex.GetType().Name + "). Inspect the authorized target and release before retrying.");
    return 1;
}
