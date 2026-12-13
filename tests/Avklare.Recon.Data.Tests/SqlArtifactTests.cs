using System.Data;
using System.Text;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Formats;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed partial class SqlCaptureTests
{
    private SqlStatementArtifactStore Artifacts => new(_database);
    private static Camt053Renderer ArtifactRenderer() => new(Environment.GetEnvironmentVariable("AVKLARE_CAMT053_XSD")
        ?? throw new InvalidOperationException("Set AVKLARE_CAMT053_XSD to the pinned XSD."));

    [SqlFact]
    public async Task ArtifactFirstEmitConvergesAndSupersessionRetainsOriginalBytes()
    {
        var original = await IssueArtifactStatementAsync(demo: true);
        var replacement = await Statements.IssueAsync(original.Request with
        {
            OperationId = Guid.NewGuid(), PredecessorId = original.Id, ReplacementReason = "Correct fixture display name",
            Rendering = original.Request.Rendering with { AccountName = "Corrected fixture" }
        }, Ct);
        using var directory = new ArtifactDirectory();
        using var barrier = new Barrier(2);
        var firstRenderer = ArtifactRenderer();
        var emission = new StatementEmission(Artifacts, Camt053Renderer.Family, Camt053Renderer.Profile, snapshot =>
        {
            Assert.Equal("Fixture", snapshot.Request.Rendering.AccountName);
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Both first emitters should render before either can commit.");
            return firstRenderer.Render(snapshot);
        });

        var deliveries = await Task.WhenAll(Task.Run(() => emission.EmitAsync(original.Id, directory.Path, Ct), Ct),
            Task.Run(() => emission.EmitAsync(original.Id, directory.Path, Ct), Ct));
        Assert.Single(deliveries, d => d.Outcome == ArtifactDeliveryOutcome.Published);
        Assert.Single(deliveries, d => d.Outcome == ArtifactDeliveryOutcome.AlreadyPresent);
        Assert.Equal(deliveries[0].Path, deliveries[1].Path);
        Assert.Equal(deliveries[0].Sha256, deliveries[1].Sha256);
        var delivery = deliveries[0];
        var bytes = await File.ReadAllBytesAsync(delivery.Path, Ct);
        var contents = Encoding.UTF8.GetString(bytes);
        Assert.Contains("<Nm>Fixture</Nm>", contents);
        Assert.Contains("<AddtlStmtInf>Demonstration</AddtlStmtInf>", contents);
        var stored = await Artifacts.FindAsync(original.Id, Camt053Renderer.Family, Ct);
        Assert.NotNull(stored);
        Assert.Equal(bytes, stored.Bytes.ToArray());
        Assert.Equal(stored.Filename, Path.GetFileName(delivery.Path));
        Assert.Equal(stored.ByteLength, bytes.Length);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), stored.Sha256);
        Assert.Equal(1, await ArtifactCountAsync(original.Id));

        // A new workflow has neither the original rendering configuration nor a working renderer.
        File.Delete(delivery.Path);
        var unavailable = new StatementEmission(Artifacts, Camt053Renderer.Family, "different-profile",
            _ => throw new InvalidOperationException("Rendering disabled."));
        var replay = await unavailable.EmitAsync(original.Id, directory.Path, Ct);
        Assert.Equal(delivery.Path, replay.Path);
        Assert.Equal(delivery.Sha256, replay.Sha256);
        Assert.Equal(Camt053Renderer.Profile, replay.Profile);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(replay.Path, Ct));
        Assert.Equal(ArtifactDeliveryOutcome.AlreadyPresent,
            (await unavailable.EmitAsync(original.Id, directory.Path, Ct)).Outcome);

        var corrected = await new StatementEmission(Artifacts, Camt053Renderer.Family, Camt053Renderer.Profile, firstRenderer.Render)
            .EmitAsync(replacement.Id, directory.Path, Ct);
        Assert.NotEqual(corrected.Path, replay.Path);
        Assert.NotEqual(corrected.Sha256, replay.Sha256);
        Assert.Contains("<Nm>Corrected fixture</Nm>", await File.ReadAllTextAsync(corrected.Path, Ct));

        var conflict = bytes.ToArray();
        conflict[^1] ^= 1;
        await File.WriteAllBytesAsync(replay.Path, conflict, Ct);
        await Assert.ThrowsAsync<ArtifactConflictException>(() => unavailable.EmitAsync(original.Id, directory.Path, Ct));
        Assert.Equal(conflict, await File.ReadAllBytesAsync(replay.Path, Ct));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [SqlFact]
    public async Task ArtifactRejectsBadMetadataAndConflictingBytesAndRollsBack()
    {
        var snapshot = await IssueArtifactStatementAsync();
        var candidate = StatementArtifact.Create(snapshot.Id, Camt053Renderer.Family, Camt053Renderer.Profile, ArtifactRenderer().Render(snapshot));
        foreach (var invalid in new[]
        {
            candidate with { ByteLength = candidate.ByteLength + 1 },
            candidate with { Sha256 = new string('0', 64) },
            candidate with { Filename = "../unsafe.xml" },
            candidate with { Profile = ".." },
            candidate with { Profile = "unsafe\0" }
        })
            Assert.Equal(51301, (await Assert.ThrowsAsync<SqlException>(() => CommitArtifactDirectAsync(invalid))).Number);
        Assert.Equal(0, await ArtifactCountAsync(snapshot.Id));
        await _lease.ExecuteAsync("""
            CREATE TRIGGER statement.IntegrationRejectArtifact ON statement.Artifact AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE Profile = 'test-rollback')
                    THROW 51399, 'Integration rollback probe.', 1;
            END;
            """);
        try
        {
            Assert.Equal(51399, (await Assert.ThrowsAsync<SqlException>(() =>
                Artifacts.CommitAsync(candidate with { Profile = "test-rollback" }, Ct))).Number);
            Assert.Equal(0, await ArtifactCountAsync(snapshot.Id));
        }
        finally
        {
            await _lease.ExecuteAsync("DROP TRIGGER statement.IntegrationRejectArtifact");
        }

        await CommitArtifactDirectAsync(candidate); // Discard result to simulate a lost acknowledgement.
        var replay = await Artifacts.CommitAsync(candidate, Ct);
        Assert.Equal(candidate.Bytes.ToArray(), replay.Bytes.ToArray());
        Assert.Equal(candidate.Sha256, replay.Sha256);
        var changed = StatementArtifact.Create(snapshot.Id, candidate.Family, candidate.Profile,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(candidate.Bytes.AsSpan()).Replace("Fixture", "fixture", StringComparison.Ordinal)));
        Assert.Equal(candidate.ByteLength, changed.ByteLength);
        foreach (var conflicting in new[] { changed, candidate with { Profile = "other" } })
            Assert.Equal(51302, (await Assert.ThrowsAsync<SqlException>(() => Artifacts.CommitAsync(conflicting, Ct))).Number);
        Assert.Equal(1, await ArtifactCountAsync(snapshot.Id));
        foreach (var sql in new[]
        {
            "UPDATE statement.Artifact SET Profile = 'changed' WHERE StatementId = @Id",
            "DELETE statement.Artifact WHERE StatementId = @Id"
        })
            Assert.Equal(51300, (await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync(sql, new { snapshot.Id }))).Number);
        Assert.Equal(candidate.Sha256, (await Artifacts.FindAsync(snapshot.Id, candidate.Family, Ct))!.Sha256);
    }

    [SqlFact]
    public async Task ArtifactSurvivesFailedFileDeliveryAndRenderingFailureCreatesNoRow()
    {
        var snapshot = await IssueArtifactStatementAsync();
        using var directory = new ArtifactDirectory();
        var schemaFailure = new Camt053Renderer(Path.Combine(directory.Path, "missing.xsd"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => new StatementEmission(Artifacts, Camt053Renderer.Family,
            Camt053Renderer.Profile, schemaFailure.Render).EmitAsync(snapshot.Id, directory.Path, Ct));
        Assert.Equal(0, await ArtifactCountAsync(snapshot.Id));
        var incompatible = await Statements.IssueAsync(await StatementRequestAsync(Scope, [], "0", "0"), Ct);
        var working = new StatementEmission(Artifacts, Camt053Renderer.Family, Camt053Renderer.Profile, ArtifactRenderer().Render);
        await Assert.ThrowsAsync<NotSupportedException>(() => working.EmitAsync(incompatible.Id, directory.Path, Ct));
        Assert.Equal(0, await ArtifactCountAsync(incompatible.Id));

        var missingDirectory = Path.Combine(directory.Path, "missing");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => working.EmitAsync(snapshot.Id, missingDirectory, Ct));
        Assert.Equal(1, await ArtifactCountAsync(snapshot.Id));
        Assert.False(Directory.Exists(missingDirectory));

        var target = Path.Combine(directory.Path, $"camt053-{snapshot.Id:N}.xml");
        Directory.CreateDirectory(target);
        try
        {
            var error = await Record.ExceptionAsync(() => working.EmitAsync(snapshot.Id, directory.Path, Ct));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            Assert.Equal(1, await ArtifactCountAsync(snapshot.Id));
            Assert.True(Directory.Exists(target));
            Assert.Empty(Directory.GetFiles(directory.Path));
        }
        finally { Directory.Delete(target); }
        var withoutRenderer = new StatementEmission(Artifacts, Camt053Renderer.Family, Camt053Renderer.Profile, schemaFailure.Render);
        var delivery = await withoutRenderer.EmitAsync(snapshot.Id, directory.Path, Ct);
        Assert.Equal(target, delivery.Path);
        var stored = await Artifacts.FindAsync(snapshot.Id, Camt053Renderer.Family, Ct);
        Assert.Equal(stored!.Bytes.ToArray(), await File.ReadAllBytesAsync(target, Ct));
    }

    private async Task<IssuedStatement> IssueArtifactStatementAsync(bool demo = false)
    {
        var network = new SourceNetworkId("offline-fixture", _network.Network);
        var scope = new ReconciliationScope(new AccountAsset(new AccountId(network, "account"), AssetId.Native(network, "USD")), Scope.Interval);
        var request = await StatementRequestAsync(scope, [StatementPosting(scope, "entry", "-0.125")], "0", "-0.125", independent: !demo);
        if (demo)
        {
            await AllowDemoAsync(network);
            request = request with { Classification = StatementClassification.Demonstration };
        }
        return await Statements.IssueAsync(request, Ct);
    }

    private Task<int> ArtifactCountAsync(Guid id) => _lease.ExecuteScalarAsync<int>(
        "SELECT COUNT(*) FROM statement.Artifact WHERE StatementId = @Id", new { Id = id });

    private Task CommitArtifactDirectAsync(StatementArtifact artifact) => _lease.ExecuteAsync("statement.CommitArtifact", new
    {
        artifact.StatementId, artifact.Family, artifact.Profile, artifact.Filename, artifact.ByteLength,
        Sha256 = Convert.FromHexString(artifact.Sha256), Bytes = artifact.Bytes.ToArray()
    }, commandType: CommandType.StoredProcedure);

    private sealed class ArtifactDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("avklare-artifact-").FullName;

        public void Dispose()
        {
            foreach (var file in Directory.GetFiles(Path))
                File.Delete(file);
            Directory.Delete(Path);
        }
    }
}
