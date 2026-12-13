using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avklare.Recon.Data;

namespace Avklare.Recon.Migrations;

public sealed record MigrationResource(int Ordinal, string Name, string Sha256Lf, string Sha256CrLf);

public sealed class MigrationManifest
{
    public IReadOnlyList<MigrationResource> Resources { get; }
    private readonly Dictionary<string, byte[]> _bytes = new(StringComparer.Ordinal);
    public MigrationManifest() : this(null) { }

    internal MigrationManifest(Func<string, byte[], byte[]>? alter)
    {
        var assembly = typeof(MigrationManifest).Assembly;
        using var input = assembly.GetManifestResourceStream("Avklare.Recon.Migrations.manifest.json")!;
        Resources = Array.AsReadOnly(JsonSerializer.Deserialize<MigrationResource[]>(input,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        if (Resources.Count != 34 || Resources.Where((r, i) => r.Ordinal != i).Any() ||
            Resources.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() != Resources.Count)
            throw new InvalidDataException("Invalid ordered deployment manifest.");
        foreach (var resource in Resources)
        {
            var source = resource.Name.StartsWith("Avklare.Recon.Data.", StringComparison.Ordinal)
                ? typeof(CaptureDatabase).Assembly : assembly;
            using var stream = source.GetManifestResourceStream(resource.Name)
                ?? throw new InvalidDataException("Missing migration resource: " + resource.Name);
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            var content = bytes.ToArray();
            if (alter is not null) content = alter(resource.Name, content);
            var digest = Hash(content);
            if (digest != resource.Sha256Lf && digest != resource.Sha256CrLf)
                throw new InvalidDataException("Migration resource digest mismatch: " + resource.Name);
            _bytes.Add(resource.Name, content);
        }
        // Neither installation path may rewrite the applied historical migration.
        using var originalStream = typeof(CaptureDatabase).Assembly.GetManifestResourceStream(
            "Avklare.Recon.Data.Migrations.014_CaptureDiagnosticsAndAtomicLineage.sql")!;
        using var original = new MemoryStream();
        originalStream.CopyTo(original);
        var oldText = Decode(original.ToArray());
        var newText = Decode(_bytes[Resources[14].Name]);
        const string oldGuard = "SET NOCOUNT ON;\nIF CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))<>N'ALGIEBA' OR DB_NAME()<>N'AvklareRecon_Test'\n    THROW 51520,'Unexpected SQL test target.',1;\n";
        const string start = "DECLARE @cycle bit=0;";
        if (!oldText.StartsWith(oldGuard + start, StringComparison.Ordinal) ||
            !newText.Contains("SESSION_CONTEXT(N'AvklareDeploymentStream')", StringComparison.Ordinal) ||
            oldText[oldGuard.Length..] != newText[newText.IndexOf(start, StringComparison.Ordinal)..])
            throw new InvalidDataException("Deployment 014 differs outside the reviewed target authorization prefix.");
        const string portfolioStart="CREATE SCHEMA portfolio AUTHORIZATION dbo;";
        var portfolio=Decode(_bytes[Resources[21].Name]);
        var testPortfolio=PortfolioSecurity.Source;
        if(testPortfolio[testPortfolio.IndexOf(portfolioStart,StringComparison.Ordinal)..]!=portfolio[portfolio.IndexOf(portfolioStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Portfolio deployment differs outside its reviewed target authorization prefix.");
        const string correctionStart="ALTER PROCEDURE portfolio.Mutate";
        var correction=Decode(_bytes[Resources[23].Name]);
        if(PortfolioSecurity.CorrectionSource[PortfolioSecurity.CorrectionSource.IndexOf(correctionStart,StringComparison.Ordinal)..]!=correction[correction.IndexOf(correctionStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Portfolio corrective deployment differs outside its reviewed authorization prefix.");
        const string probeStart="ALTER PROCEDURE opening.Work";
        var probe=Decode(_bytes[Resources[26].Name]);
        if(probe[probe.IndexOf(probeStart,StringComparison.Ordinal)..] != OpeningSecurity.CorrectionSource[OpeningSecurity.CorrectionSource.IndexOf(probeStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Opening correction differs outside reviewed authorization prefix.");
        var publication=Decode(_bytes[Resources[27].Name]);
        if(publication[publication.IndexOf(probeStart,StringComparison.Ordinal)..] != OpeningSecurity.PublicationSource[OpeningSecurity.PublicationSource.IndexOf(probeStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Opening publication differs outside reviewed authorization prefix.");
        ValidateOpening(Decode(_bytes[Resources[25].Name]));
        const string managedStart = "CREATE SCHEMA managed AUTHORIZATION dbo;";
        var managed = Decode(_bytes[Resources[28].Name]);
        if (managed[managed.IndexOf(managedStart,StringComparison.Ordinal)..] !=
            ManagedWalletSecurity.Source[ManagedWalletSecurity.Source.IndexOf(managedStart,StringComparison.Ordinal)..] +
            "\nGO\nGRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareManagedRuntime;\n")
            throw new InvalidDataException("Managed wallet deployment differs from reviewed source.");
        const string retirementStart = "ALTER PROCEDURE managed.Owner";
        var retirement = Decode(_bytes[Resources[29].Name]);
        if (retirement[retirement.IndexOf(retirementStart,StringComparison.Ordinal)..].Trim() !=
            ManagedWalletSecurity.RetirementSource[ManagedWalletSecurity.RetirementSource.IndexOf(retirementStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Managed retirement deployment differs from reviewed source.");
        const string liveStart = "CREATE TABLE managed.LiveIntent";
        var live = Decode(_bytes[Resources[30].Name]);
        if (live[live.IndexOf(liveStart,StringComparison.Ordinal)..].Trim() !=
            ManagedWalletSecurity.LiveSource[ManagedWalletSecurity.LiveSource.IndexOf(liveStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Managed live evidence deployment differs from reviewed source.");
        const string scopedClaimStart = "CREATE PROCEDURE managed.ClaimScoped";
        var scopedClaim = Decode(_bytes[Resources[31].Name]);
        if (scopedClaim[scopedClaim.IndexOf(scopedClaimStart,StringComparison.Ordinal)..].Trim() !=
            ManagedWalletSecurity.ScopedClaimSource[ManagedWalletSecurity.ScopedClaimSource.IndexOf(scopedClaimStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Managed scoped claim deployment differs from reviewed source.");
        var shape=Decode(_bytes[Resources[24].Name]);
        if(PortfolioSecurity.ShapeSource[PortfolioSecurity.ShapeSource.IndexOf(correctionStart,StringComparison.Ordinal)..]!=shape[shape.IndexOf(correctionStart,StringComparison.Ordinal)..])
            throw new InvalidDataException("Portfolio shape deployment differs outside its reviewed authorization prefix.");
    }

    private static void ValidateOpening(string deployed)
    {
        const string start="CREATE SCHEMA opening AUTHORIZATION dbo;";
        const string tail="\nGO\nGRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareOpeningRuntime;\nGRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareOpeningWorker;\n";
        if (deployed[deployed.IndexOf(start,StringComparison.Ordinal)..] != OpeningSecurity.Source[OpeningSecurity.Source.IndexOf(start,StringComparison.Ordinal)..] + tail)
            throw new InvalidDataException("Opening deployment differs outside reviewed authorization and release permissions.");
    }

    internal byte[] Bytes(MigrationResource resource) => _bytes[resource.Name].ToArray();
    public int ScriptCount(int version) => version switch { 14 => 15, 15 => 17, 16 => 18, 17 => 20, 18 => 21, 19 => 23, 20 => 24, 21 => 25, 22 => 26, 23 => 27, 24 => 28, 25 => 29, 26 => 30, 27 => 31, 28 => 32, 29 => 33, 30 => 34,
        _ => throw new ArgumentException("Unknown deployment release.") };
    public string ReleaseHash(int version) => Hash(Encoding.UTF8.GetBytes(string.Join('\n', Resources.Take(ScriptCount(version))
        .Select(r => $"{r.Ordinal}\t{r.Name}\t{r.Sha256Lf}\t{r.Sha256CrLf}")) + "\n"));
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Decode(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes)
        .Replace("\r\n", "\n", StringComparison.Ordinal);
}
