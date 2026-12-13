using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed partial class SqlCaptureTests
{
    [SqlFact]
    public async Task VerificationPublicationReplaysIdenticallyAndRejectsConflicts()
    {
        var store = new SqlVerificationStore(_database);
        var operation = Guid.NewGuid();
        var publication = VerificationSample(operation);
        await Task.WhenAll(store.PublishAsync(publication, Ct), store.PublishAsync(publication, Ct));
        var retained = Assert.IsType<VerificationPublication>(await store.ReadAsync(operation, Ct));
        Assert.Equal(publication.Manifest, retained.Manifest);
        Assert.Equal(publication.Payloads.Select(row => Convert.ToHexString(row.Bytes)),
            retained.Payloads.Select(row => Convert.ToHexString(row.Bytes)));
        var conflict = await Assert.ThrowsAsync<SqlException>(() =>
            store.PublishAsync(VerificationSample(operation, marker: 2), Ct));
        Assert.Equal(51401, conflict.Number);

        var immutable = await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync(
            "UPDATE verification.Payload SET Bytes=Bytes WHERE OperationId=@operation", new { operation }));
        Assert.Equal(51402, immutable.Number);
    }

    [SqlFact]
    public async Task VerificationRuntimeCannotPublishOrReadFixtureResults()
    {
        var fixture = VerificationSample(Guid.NewGuid());
        await PublishDirect(fixture);
        await _lease.ExecuteAsync("""
            CREATE USER Mission012RuntimeProbe WITHOUT LOGIN;
            ALTER ROLE AvklareVerificationRuntime ADD MEMBER Mission012RuntimeProbe;
            """);
        try
        {
            await _lease.ExecuteAsync("EXECUTE AS USER = 'Mission012RuntimeProbe'");
            try
            {
                foreach (var candidate in new[] { fixture, VerificationSample(Guid.NewGuid()),
                    VerificationSample(Guid.NewGuid(), trust: "corroborated", policy: "xrpl-testnet-v1") })
                {
                    var error = await Assert.ThrowsAsync<SqlException>(() => PublishDirect(candidate));
                    Assert.Equal(candidate.Manifest.Contains("deterministic-test-v1", StringComparison.Ordinal) ? 51403 : 51400,
                        error.Number);
                }
                Assert.Null(await _lease.QuerySingleOrDefaultAsync<string>(
                    "verification.ReadPublication", new { fixture.OperationId }, commandType: CommandType.StoredProcedure));
                await PublishDirect(OperationalSample(Guid.NewGuid()));
            }
            finally { await _lease.ExecuteAsync("REVERT"); }
        }
        finally { await _lease.ExecuteAsync("DROP USER Mission012RuntimeProbe"); }
    }

    [SqlFact]
    public async Task LinkedReverificationRequiresMatchingCompleteReportBackedHistory()
    {
        var parent = OperationalSample(Guid.NewGuid());
        await PublishDirect(parent);
        var child = OperationalSample(Guid.NewGuid(), parent.OperationId);
        await PublishDirect(child);
        Assert.NotNull(await new SqlVerificationStore(_database).ReadAsync(child.OperationId, Ct));

        var incomplete = OperationalSample(Guid.NewGuid(), incomplete: true);
        await PublishDirect(incomplete);
        var unusable = OperationalSample(Guid.NewGuid(), inconsistentReport: true);
        await PublishDirect(unusable);
        foreach (var invalid in new[]
        {
            OperationalSample(Guid.NewGuid(), parent.OperationId, reset: true),
            OperationalSample(Guid.NewGuid(), parent.OperationId, inconsistentReport: true),
            OperationalSample(Guid.NewGuid(), incomplete.OperationId),
            OperationalSample(Guid.NewGuid(), unusable.OperationId)
        })
        {
            Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(invalid))).Number);
            Assert.Null(await new SqlVerificationStore(_database).ReadAsync(invalid.OperationId, Ct));
        }
    }

    [SqlFact]
    public async Task VerificationSqlChecksManifestAndPayloadsIndependently()
    {
        var candidate = VerificationSample(Guid.NewGuid());
        var claimed = VerificationSample(Guid.NewGuid(), trust: "corroborated", policy: "xrpl-testnet-v1");
        Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(claimed))).Number);
        var malformed = candidate.Manifest.Replace("\"byteLength\":1", "\"byteLength\":2", StringComparison.Ordinal);
        Assert.NotEqual(candidate.Manifest, malformed);
        Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(
            candidate with { Manifest = malformed, ManifestSha256 = VerificationPublication.HashManifest(malformed) }))).Number);
        var changed = candidate.Payloads.Select(row => row.Ordinal == 1 ? row with { Bytes = [7] } : row).ToArray();
        Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(candidate with { Payloads = changed }))).Number);
        var tooLarge = candidate.Manifest[..^1] + ",\"oversized\":\"" + new string('x', 1048576) + "\"}";
        Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(candidate with
        {
            Manifest = tooLarge, ManifestSha256 = VerificationPublication.HashManifest(tooLarge)
        }))).Number);
        foreach (var kind in new[] { "report", "replay" })
        {
            var overBudget = VerificationSample(Guid.NewGuid(), responseCount: 3, responseSize: 2097152);
            var rows = overBudget.Payloads.Select(row => row.Kind == "response" ? row with { Kind = kind } : row).ToArray();
            Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => PublishDirect(overBudget with { Payloads = rows }))).Number);
        }
        Assert.Null(await new SqlVerificationStore(_database).ReadAsync(candidate.OperationId, Ct));
    }

    [SqlFact]
    public async Task VerificationPublicationRollsBackIfPayloadInsertFails()
    {
        var store = new SqlVerificationStore(_database);
        var candidate = VerificationSample(Guid.NewGuid());
        await _lease.ExecuteAsync($"""
            CREATE TRIGGER verification.IntegrationRejectPayload ON verification.Payload AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE OperationId = '{candidate.OperationId:D}')
                    THROW 51409, 'Integration rollback probe.', 1;
            END;
            """);
        try
        {
            Assert.Equal(51409, (await Assert.ThrowsAsync<SqlException>(() => store.PublishAsync(candidate, Ct))).Number);
            Assert.Null(await store.ReadAsync(candidate.OperationId, Ct));
            Assert.Equal(0, await _lease.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM verification.Payload WHERE OperationId=@OperationId", new { candidate.OperationId }));
        }
        finally
        {
            await _lease.ExecuteAsync("DROP TRIGGER verification.IntegrationRejectPayload");
        }
    }

    [SqlFact]
    public async Task MeasuresBoundedVerificationEvidenceStorage()
    {
        var store = new SqlVerificationStore(_database);
        foreach (var count in new[] { 1, 8 })
        {
            var candidate = VerificationSample(Guid.NewGuid(), responseCount: count, responseSize: 2 * 1024 * 1024);
            var before = await UsedLogBytes();
            var stopwatch = Stopwatch.StartNew();
            await store.PublishAsync(candidate, Ct);
            var commit = stopwatch.Elapsed.TotalMilliseconds;
            var after = await UsedLogBytes();
            stopwatch.Restart();
            var retained = Assert.IsType<VerificationPublication>(await store.ReadAsync(candidate.OperationId, Ct));
            var reload = stopwatch.Elapsed.TotalMilliseconds;
            var bytes = await _lease.ExecuteScalarAsync<long>("""
                SELECT SUM(CONVERT(bigint,DATALENGTH(Bytes))) FROM verification.Payload WHERE OperationId=@OperationId
                """, new { candidate.OperationId });
            Assert.Equal(count * 2097152 + 3L, bytes);
            Assert.Equal(candidate.Manifest, retained.Manifest);
            output.WriteLine($"payload_bytes={bytes} publish_ms={commit:F1} reload_ms={reload:F1} " +
                $"database_used_log_delta_bytes={(before is not null && after is not null ? after - before : null)}");
        }
        var exceeds = VerificationSample(Guid.NewGuid(), responseCount: 9, responseSize: 2 * 1024 * 1024);
        Assert.Equal(51400, (await Assert.ThrowsAsync<SqlException>(() => store.PublishAsync(exceeds, Ct))).Number);
    }

    private async Task<long?> UsedLogBytes()
    {
        try { return await _lease.ExecuteScalarAsync<long>("SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage"); }
        catch (SqlException ex) when (ex.Number is 229 or 297 or 300) { return null; }
    }

    private async Task PublishDirect(VerificationPublication publication)
    {
        using var rows = new DataTable();
        rows.Columns.Add("Ordinal", typeof(int));
        rows.Columns.Add("Kind", typeof(string));
        rows.Columns.Add("ByteLength", typeof(int));
        rows.Columns.Add("Sha256", typeof(byte[]));
        rows.Columns.Add("Bytes", typeof(byte[]));
        foreach (var row in publication.Payloads)
            rows.Rows.Add(row.Ordinal, row.Kind, row.ByteLength, row.Sha256, row.Bytes);
        await _lease.ExecuteAsync("verification.Publish", new
        {
            publication.OperationId, publication.Manifest, publication.ManifestSha256,
            Payloads = rows.AsTableValuedParameter("verification.PayloadInput")
        }, commandType: CommandType.StoredProcedure);
    }

    private static VerificationPublication VerificationSample(Guid id, byte marker = 1, Guid? parent = null,
        int responseCount = 1, int responseSize = 1, string trust = "corroborated", string policy = "deterministic-test-v1")
    {
        var files = new List<VerificationPayload>
        {
            VerificationPayload.Create(1, "report", [marker]),
            VerificationPayload.Create(2, "report", [marker]),
            VerificationPayload.Create(3, "replay", [marker])
        };
        for (var i = 0; i < responseCount; i++)
        {
            var bytes = new byte[responseSize];
            new Random(i).NextBytes(bytes);
            files.Add(VerificationPayload.Create(i + 4, "response", bytes));
        }
        var manifest = JsonSerializer.Serialize(new
        {
            version = 1, operationId = id, parentId = parent, session = id, networkId = 1,
            first = 101, last = 101, policy, trust, outcome = "completed", coverage = "complete",
            startedUtc = "2026-11-26T00:00:00Z", finishedUtc = "2026-11-26T00:00:01Z",
            accounts = new[] { "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa" },
            endpoints = new[]
            {
                new { endpoint = "fixture-a", session = "a" }, new { endpoint = "fixture-b", session = "b" }
            },
            toolchain = new { version = 1 },
            files = files.Select(row => new
            {
                ordinal = row.Ordinal, kind = row.Kind, byteLength = row.ByteLength,
                sha256 = Convert.ToHexString(row.Sha256), name = $"file-{row.Ordinal}"
            })
        });
        return new(id, manifest, VerificationPublication.HashManifest(manifest), files);
    }

    private static VerificationPublication OperationalSample(Guid id, Guid? parent = null, bool reset = false,
        bool incomplete = false, bool inconsistentReport = false)
    {
        const string endpoint = "https://s.altnet.rippletest.net:51234/";
        const string account = "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa";
        var session = $"testnet-1-session-{Guid.NewGuid():N}";
        object[] Headers(bool different) =>
        [
            new { ledger = 100, hash = new string(different ? 'D' : 'A', 64),
                parentHash = new string('C', 64), transactionRoot = new string('0', 64) },
            new { ledger = 101, hash = new string(different ? 'E' : 'B', 64),
                parentHash = new string(different ? 'D' : 'A', 64), transactionRoot = new string('0', 64) }
        ];
        var report = JsonSerializer.SerializeToUtf8Bytes(new
        {
            experiment = "xrpl-testnet-independent-ledger-v1", outcome = "Completed", boundariesRechecked = !incomplete,
            networkId = 1, first = 101, last = 101, account, endpoint, session, pinned = Headers(reset || inconsistentReport)
        });
        var files = new[]
        {
            VerificationPayload.Create(1, "report", report), VerificationPayload.Create(2, "response", [1]),
            VerificationPayload.Create(3, "replay", [2])
        };
        var manifest = JsonSerializer.Serialize(new
        {
            version = 1, operationId = id, parentId = parent, session = id, networkId = 1,
            first = 101, last = 101, policy = "xrpl-testnet-v1", trust = incomplete ? "uncorroborated" : "attested",
            outcome = incomplete ? "failed" : "completed", coverage = "unknown", failure = incomplete ? "Missing header." : null,
            startedUtc = "2026-11-26T00:00:00Z", finishedUtc = "2026-11-26T00:00:01Z", accounts = new[] { account },
            endpoints = new[] { new { endpoint, session, headers = incomplete ? [] : Headers(reset),
                result = new { transactionTree = "MatchesRetainedHeaders" } } },
            toolchain = new { build = "fixture", codec = "fixture", model = "fixture",
                classifier = new string('A', 64), dependencyLock = new string('B', 64) },
            files = files.Zip(new[] { "1/report.json", "1/001-server_info.json", "tools/fixture" },
                (row, name) => new { ordinal = row.Ordinal, kind = row.Kind, byteLength = row.ByteLength,
                    sha256 = Convert.ToHexString(row.Sha256), name })
        });
        return new(id, manifest, VerificationPublication.HashManifest(manifest), files);
    }
}
