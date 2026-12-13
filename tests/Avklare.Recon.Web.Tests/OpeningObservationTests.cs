using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Testing;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed partial class PortfolioTests
{
    public static OpeningDatabase OpeningRuntime(bool worker = false, string? name = null)
    {
        var principal = worker ? "Mission017OpeningWorker" : "Mission017OpeningRuntime";
        name ??= SqlFoundation.WebDatabase;
        return new(SqlFoundation.TestConnection(name),
            new("ALGIEBA", "ALGIEBA", name, principal, SqlFoundation.Manifest.ReleaseHash(SqlFoundation.ReleaseVersion(name)), true), worker,
            async (c, t) => await c.ExecuteAsync(new CommandDefinition("EXECUTE AS USER='" + principal + "'", cancellationToken: t)));
    }
    private static SqlOpeningObservations Openings() => new(OpeningRuntime());
    private static SqlOpeningWork Work() => new(OpeningRuntime(true));
    private static async Task WaitOpeningRate()
    {
        // Respect the production request rate during validation; never relax its hard ceilings.
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var delay=await admin.ExecuteScalarAsync<int>("SELECT CASE WHEN COUNT(*)>=(SELECT GlobalMinute FROM opening.Policy WHERE Id=1) THEN DATEDIFF(millisecond,SYSUTCDATETIME(),DATEADD(second,61,MIN(CreatedUtc))) ELSE 0 END FROM opening.Job WHERE CreatedUtc>=DATEADD(second,-60,SYSUTCDATETIME())");
        if(delay>0)await Task.Delay(delay);
    }
    private async Task<(PortfolioActor Actor, PortfolioWallet Wallet, OpeningJob Job)> Opening()
    {
        var a = await Actor(); var w = await Store().ExecuteAsync(a, Register());
        await WaitOpeningRate();
        return (a, w, await Openings().ReserveAsync(a, Guid.NewGuid(), w.WalletId, w.Version));
    }
    private static OpeningResult Incomplete(OpeningJob job) => new("Unavailable", false, job.Generation, job.SessionId, "offline://test", "opening-reader-2", "opening-policy-2", "EndpointAttested", "Unknown", null, null, null, null, []);
    private static async Task Finish(Guid worker, OpeningJob job) => await Work().PublishAsync(worker, job, Incomplete(job), CancellationToken.None);
    [Fact]
    public async Task OpeningOfflineEvidenceExplicitAcceptanceIdempotencyAndDeclarationsRemainImmutable()
    {
        var (a, w, job) = await Opening(); var store = Openings();
        Assert.Equal(job, await store.ReserveAsync(a, job.JobId, w.WalletId, 1));
        await Assert.ThrowsAsync<SqlException>(() => store.ReserveAsync(a, job.JobId, w.WalletId, 2));
        var f = new OpeningFixture(){Issued="1e-96"}; Assert.True(await new OpeningWorker(Work(), new XrplOpeningReader(f.Endpoint), f).RunOnceAsync(Guid.NewGuid()));
        var published = Assert.Single(await store.ReadAsync(a, w.WalletId)); var result = JsonSerializer.Deserialize<OpeningResult>(published.Result!)!;
        Assert.True(result.Complete); Assert.Empty(await store.SelectionsAsync(a, w.WalletId));
        Assert.Equal("0."+new string('0',95)+"1",result.Assets[1].Quantity);
        var operation = Guid.NewGuid(); await store.AcceptAsync(a, operation, job.JobId); await store.AcceptAsync(a, operation, job.JobId);
        Assert.Single(await store.SelectionsAsync(a, w.WalletId)); Assert.Equal(w, Assert.Single(await Store().ReadAsync(a)));
        Assert.Single(await Store().RevisionsAsync(a, w.WalletId));
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var bytes = (await admin.QueryAsync<(byte[] Request, byte[] Response)>("SELECT q.Payload,r.Payload FROM opening.Exchange x JOIN opening.Evidence q ON q.Hash=x.RequestHash JOIN opening.Evidence r ON r.Hash=x.ResponseHash WHERE x.JobId=@id ORDER BY x.Attempt", new { id = job.JobId })).ToArray();
        Assert.Equal(f.Transcript.Count, bytes.Length);
        for (var i = 0; i < bytes.Length; i++) { Assert.Equal(f.Transcript[i].Request, bytes[i].Request); Assert.Equal(f.Transcript[i].Response, bytes[i].Response); }
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Evidence WHERE Hash<>HASHBYTES('SHA2_256',Payload)"));
    }
    [Theory]
    [InlineData("Viewer")][InlineData("Administrator")][InlineData("Accountant")]
    public async Task OpeningOwnersRemainIsolatedAcrossRoles(string role)
    {
        var (a, w, job) = await Opening(); var other = await Actor(role); var s = Openings();
        Assert.Empty(await s.ReadAsync(other, w.WalletId)); Assert.Empty(await s.SelectionsAsync(other, w.WalletId));
        await Assert.ThrowsAsync<SqlException>(() => s.ReserveAsync(other, Guid.NewGuid(), w.WalletId, 1));
        await Assert.ThrowsAsync<SqlException>(() => s.AcceptAsync(other, Guid.NewGuid(), job.JobId));
        var worker = Guid.NewGuid(); await Finish(worker, (await Work().ClaimAsync(worker))!);
        Assert.Single(await s.ReadAsync(a, w.WalletId));
    }
    [Theory]
    [InlineData("Revision")][InlineData("Retirement")][InlineData("Generation")][InlineData("Revocation")]
    public async Task OpeningStaleAcceptancePreservesEvidence(string change)
    {
        var (a, w, job) = await Opening(); var f = new OpeningFixture(); await new OpeningWorker(Work(), new XrplOpeningReader(f.Endpoint), f).RunOnceAsync(Guid.NewGuid());
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        if (change is "Revision" or "Retirement") await Store().ExecuteAsync(a, new(Guid.NewGuid(), change == "Revision" ? "Revise" : "Retire", w.WalletId, 1, w.Address, w.Label, w.OpeningDate, []));
        if (change == "Generation") await admin.ExecuteAsync("UPDATE opening.Policy SET Generation='offline-policy-generation-2' WHERE Id=1");
        if (change == "Revocation") await admin.ExecuteAsync("UPDATE [identity].AspNetUsers SET SecurityStamp=NEWID() WHERE Id=@id", new { id = a.UserId });
        try { await Assert.ThrowsAsync<SqlException>(() => Openings().AcceptAsync(a, Guid.NewGuid(), job.JobId)); }
        finally { if (change == "Generation") await admin.ExecuteAsync("UPDATE opening.Policy SET Generation='offline-policy-generation-1' WHERE Id=1"); }
        Assert.Equal(1, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Terminal WHERE JobId=@id AND Complete=1", new { id = job.JobId }));
    }
    [Fact]
    public async Task OpeningAtomicOwnerGlobalReservationAndRetentionLimits()
    {
        var a=await Actor();var w=await Store().ExecuteAsync(a,Register());var s=Openings();await WaitOpeningRate();
        var contenders = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => { try { return await s.ReserveAsync(a, Guid.NewGuid(), w.WalletId, 1); } catch (SqlException e) when (e.Number == 51905) { return null; } }));
        Assert.Single(contenders,j=>j is not null);
        var second = await Opening(); var thirdActor = await Actor(); var thirdWallet = await Store().ExecuteAsync(thirdActor, Register());
        Assert.Equal(51905, (await Assert.ThrowsAsync<SqlException>(() => s.ReserveAsync(thirdActor, Guid.NewGuid(), thirdWallet.WalletId, 1))).Number);
        for (var i = 0; i < 2; i++) { var worker = Guid.NewGuid(); await Finish(worker, (await Work().ClaimAsync(worker))!); }
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var count = await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Job");
        await admin.ExecuteAsync("UPDATE opening.Policy SET GlobalJobs=@count WHERE Id=1", new { count });
        try { await Assert.ThrowsAsync<SqlException>(() => s.ReserveAsync(thirdActor, Guid.NewGuid(), thirdWallet.WalletId, 1)); }
        finally { await admin.ExecuteAsync("UPDATE opening.Policy SET GlobalJobs=128 WHERE Id=1"); }
        Assert.Single(await s.ReadAsync(a, w.WalletId)); Assert.Single(await s.ReadAsync(second.Actor, second.Wallet.WalletId));
    }
    [Fact]
    public async Task OpeningLeaseFencingRecoveryCountsAbandonedAttemptsAndRejectsOldWorker()
    {
        var (_, _, job) = await Opening(); var work = Work(); var oldWorker = Guid.NewGuid(); var claimed = (await work.ClaimAsync(oldWorker))!;
        var request = Encoding.UTF8.GetBytes("{\"method\":\"server_info\",\"params\":[{\"api_version\":2}]}");
        await work.DispatchAsync(oldWorker, claimed, "identity", request, CancellationToken.None);
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync("UPDATE opening.Job SET LeaseUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE JobId=@id", new { id = job.JobId });
        var nextWorker = Guid.NewGuid(); var recovered = (await work.ClaimAsync(nextWorker))!; Assert.Equal(claimed.Fence + 1, recovered.Fence);
        await Assert.ThrowsAsync<SqlException>(() => work.RecordAsync(oldWorker, claimed, 1, [1], null, CancellationToken.None));
        Assert.Equal(2097152, await admin.ExecuteScalarAsync<int>("SELECT ChargedBytes FROM opening.Job WHERE JobId=@id", new { id = job.JobId }));
        await Finish(nextWorker, recovered);
        Assert.Equal(1, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Exchange WHERE JobId=@id", new { id = job.JobId }));
    }
    [Theory]
    [InlineData("Attempts")][InlineData("ChargedBytes")][InlineData("DeadlineUtc")]
    public async Task OpeningDurableBudgetsStopBeforeDispatch(string column)
    {
        var (_, _, job) = await Opening(); var work = Work(); var worker = Guid.NewGuid(); var claimed = (await work.ClaimAsync(worker))!;
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        var assignment = column switch { "Attempts" => "Attempts=96", "ChargedBytes" => "ChargedBytes=16777216", _ => "DeadlineUtc=DATEADD(second,-1,SYSUTCDATETIME())" };
        await admin.ExecuteAsync("UPDATE opening.Job SET " + assignment + " WHERE JobId=@id", new { id = job.JobId });
        await Assert.ThrowsAsync<InvalidDataException>(() => work.DispatchAsync(worker, claimed, "identity", Encoding.UTF8.GetBytes("{\"method\":\"server_info\"}"), CancellationToken.None));
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Exchange WHERE JobId=@id", new { id = job.JobId }));
        await Finish(worker, claimed);
    }
    [Theory]
    [InlineData("AccountAbsent")][InlineData("UnboundAbsent")][InlineData("Pagination")][InlineData("Liability")][InlineData("TransportFailure")]
    public async Task OpeningIncompleteOrFailedObservationsCannotBeAccepted(string mode)
    {
        var (a, _, job) = await Opening(); var f = new OpeningFixture(mode); await new OpeningWorker(Work(), new XrplOpeningReader(f.Endpoint), f).RunOnceAsync(Guid.NewGuid());
        await Assert.ThrowsAsync<SqlException>(() => Openings().AcceptAsync(a, Guid.NewGuid(), job.JobId));
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        if (mode == "TransportFailure") Assert.Equal(2, await admin.ExecuteScalarAsync<int>("SELECT Attempts FROM opening.Job WHERE JobId=@id", new { id = job.JobId }));
        if (mode == "Pagination") Assert.Equal(16, await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Exchange WHERE JobId=@id AND Probe LIKE 'lines:%'", new { id = job.JobId }));
    }
    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task OpeningRuntimeRolesCannotReadTablesOrCrossCapability(bool worker)
    {
        await using var c = await OpeningRuntime(worker).OpenAsync();
        foreach (var sql in new[] { "SELECT * FROM opening.Job", "SELECT * FROM opening.Evidence", "SELECT * FROM portfolio.Wallet", "SELECT * FROM [identity].AspNetUsers", "SELECT * FROM capture.Network", "UPDATE opening.Policy SET OwnerJobs=OwnerJobs", "EXEC portfolio.Authorize NULL,NULL,0", worker ? "EXEC opening.Owner NULL,NULL,'Read'" : "EXEC opening.Work 'Claim',NULL" })
            await Assert.ThrowsAsync<SqlException>(() => c.ExecuteAsync(sql));
    }
    [Fact]
    public async Task OpeningDistinctHeaderPageAndRetryBudgetsAndUnsupportedMethodsAreSqlEnforced()
    {
        var (_,_,job)=await Opening();var worker=Guid.NewGuid();var work=Work();var claimed=(await work.ClaimAsync(worker))!;
        async Task Record(string probe, string method, object? arguments = null, bool fail = false)
        {
            var request = JsonSerializer.SerializeToUtf8Bytes(new { method, @params = new[] { arguments ?? new { } } });
            var attempt = await work.DispatchAsync(worker, claimed, probe, request, CancellationToken.None);
            var response = JsonSerializer.SerializeToUtf8Bytes(new { result = new {
                ledger_hash = OpeningFixture.Hash(uint.TryParse(probe.Split(':').Last(), out var index) ? index : 0) } });
            await work.RecordAsync(worker, claimed, attempt, fail ? null : response, fail ? "TransportFailure" : null, CancellationToken.None);
        }
        await Assert.ThrowsAsync<SqlException>(() => Record("identity", "submit"));
        await Assert.ThrowsAsync<SqlException>(() => Record("header:1", "ledger", new { ledger_index = 2 }));
        for (var i = 1; i <= 32; i++) await Record("header:" + i, "ledger", new { ledger_index = i });
        await Assert.ThrowsAsync<InvalidDataException>(() => Record("header:33", "ledger", new { ledger_index = 33 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Record("header:1", "ledger", new { ledger_index = 1 }));
        var first = new { ledger_hash = OpeningFixture.Hash(1) };
        await Record("recheck:1", "ledger", first, fail: true);
        await Record("recheck:1", "ledger", first);
        await Assert.ThrowsAsync<InvalidDataException>(() => Record("recheck:1", "ledger", first));
        var second = new { ledger_hash = OpeningFixture.Hash(2) };
        await Record("recheck:2", "ledger", second, fail: true);
        await Record("recheck:2", "ledger", second, fail: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => Record("recheck:2", "ledger", second));
        await Assert.ThrowsAsync<InvalidDataException>(() => Record("recheck:3", "ledger", new { ledger_hash = OpeningFixture.Hash(3) }));
        for (var i = 0; i < 16; i++) await Record("lines:" + i, "account_lines");
        await Assert.ThrowsAsync<SqlException>(() => Record("lines:16", "account_lines"));
        await Finish(worker, claimed);
    }
    [Fact]
    public async Task OpeningDirectSqlPublicationRequiresExactShapeAndPinnedEvidence()
    {
        var (_, _, job) = await Opening();
        var worker = Guid.NewGuid();
        var work = Work();
        var claimed = Assert.IsType<OpeningJob>(await work.ClaimAsync(worker));
        var fixture = new OpeningFixture("AdvancedHead");
        var reader = new XrplOpeningReader(fixture.Endpoint);
        await using var c = await OpeningRuntime(true).OpenAsync();
        Task Publish(string result) => c.ExecuteAsync("opening.Work", new
        {
            Action = "Publish", Worker = worker, job.JobId, claimed.Fence, Result = result
        }, commandType: CommandType.StoredProcedure);
        var preview = await reader.ReadAsync(claimed, (_, request, token) => fixture.SendAsync(request, token), CancellationToken.None);
        Assert.True(preview.Complete);
        var previewJson = JsonSerializer.Serialize(preview);
        Assert.Equal(51904, (await Assert.ThrowsAsync<SqlException>(() => Publish(previewJson))).Number);
        fixture = new OpeningFixture("AdvancedHead");
        var result = await reader.ReadAsync(claimed, async (probe, request, token) =>
        {
            var attempt = await work.DispatchAsync(worker, claimed, probe, request, token);
            if (probe is "identity_final" or "recheck:9" or "recheck:10")
            {
                await work.RecordAsync(worker, claimed, attempt, null, "TransportFailure", token);
                Assert.Equal(51904, (await Assert.ThrowsAsync<SqlException>(() => Publish(previewJson))).Number);
                attempt = await work.DispatchAsync(worker, claimed, probe, request, token);
            }
            var response = await fixture.SendAsync(request, token);
            await work.RecordAsync(worker, claimed, attempt, response, null, token);
            return response;
        }, CancellationToken.None);
        var json = JsonSerializer.Serialize(result);
        async Task Reject(Action<JsonObject, JsonArray> change, int code = 51902)
        {
            var root = JsonNode.Parse(json)!.AsObject();
            change(root, root["Assets"]!.AsArray());
            Assert.Equal(code, (await Assert.ThrowsAsync<SqlException>(() => Publish(root.ToJsonString()))).Number);
        }
        await Reject((r, _) => r["Extra"] = 0);
        await Reject((r, _) => r["Complete"] = "true");
        await Reject((r, _) => r["Predecessor"] = "9");
        await Reject((r, _) => r["PredecessorHash"] = new string('z', 64));
        await Reject((r, _) => r["PredecessorHash"] = OpeningFixture.Hash(8), 51904);
        await Reject((r, _) => r["Endpoint"] = "https://external.example");
        await Reject((r, _) => r["SessionId"] = claimed.SessionId + "suffix");
        await Reject((r, _) => r["HistoryCompleteness"] = "Verified");
        await Reject((r, _) => r["Assets"] = new JsonObject());
        await Reject((_, a) => a[0]!.AsObject().Remove("Issuer"));
        await Reject((_, a) => a[0]!["Unit"] = "drops ");
        await Reject((_, a) => a[0]!["Quantity"] = 100);
        await Reject((_, a) => a[0]!["Quantity"] = "18446744073709551616");
        await Reject((_, a) => a[1]!["Quantity"] = "1.0");
        await Reject((_, a) => a[1]!["Quantity"] = "1e0");
        await Reject((_, a) => a[1]!["Issuer"] = OpeningFixture.Address);
        await Reject((_, a) => a[1]!["Issuer"] = OpeningFixture.Issuer[..^1] + "x");
        await Reject((_, a) => a[1]!["Interpretation"] = "IssuerLiabilityUnsupported");
        await Reject((_, a) => a.Add(a[1]!.DeepClone()));
        Assert.Equal(51902, (await Assert.ThrowsAsync<SqlException>(() =>
            Publish(json.Insert(1, "\"Complete\":true,")))).Number);
        Assert.Equal(51902, (await Assert.ThrowsAsync<SqlException>(() =>
            Publish(json.Replace("\"Issuer\":null", "\"Issuer\":null,\"Issuer\":null", StringComparison.Ordinal)))).Number);
        await Publish(json);
    }
    [Fact]
    public async Task OpeningRevokedAuthorityIsRecheckedBeforeDispatchWithoutAnExchange()
    {
        var (actor,_,job)=await Opening();var worker=Guid.NewGuid();var claimed=(await Work().ClaimAsync(worker))!;
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync("UPDATE [identity].AspNetUsers SET IsActive=0,SecurityStamp=NEWID() WHERE Id=@id",new{id=actor.UserId});
        await Assert.ThrowsAsync<InvalidDataException>(()=>Work().DispatchAsync(worker,claimed,"identity",Encoding.UTF8.GetBytes("{\"method\":\"server_info\"}"),CancellationToken.None));
        Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT Attempts FROM opening.Job WHERE JobId=@id",new{id=job.JobId}));await Finish(worker,claimed);
    }
    [Fact]
    public async Task OpeningPublicationRollsBackTerminalAndJobTogetherOnSqlFailure()
    {
        var (_,_,job)=await Opening();var worker=Guid.NewGuid();var claimed=(await Work().ClaimAsync(worker))!;
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        await admin.ExecuteAsync("CREATE TRIGGER opening.Mission017Rollback ON opening.Terminal AFTER INSERT AS THROW 51988,'Injected mission rollback.',1;");
        try
        {
            var error=await Assert.ThrowsAsync<SqlException>(()=>admin.ExecuteAsync("opening.Work",new{Action="Publish",Worker=worker,job.JobId,claimed.Fence,Result=JsonSerializer.Serialize(Incomplete(claimed))},commandType:CommandType.StoredProcedure));Assert.Equal(51988,error.Number);
            Assert.Equal("Running",await admin.ExecuteScalarAsync<string>("SELECT State FROM opening.Job WHERE JobId=@id",new{id=job.JobId}));
            Assert.Equal(0,await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opening.Terminal WHERE JobId=@id",new{id=job.JobId}));
        }
        finally{await admin.ExecuteAsync("DROP TRIGGER opening.Mission017Rollback");}
        await Finish(worker,claimed);
    }
    [Fact]
    public async Task OpeningOversizedResponseIsRefusedAndFailureRetainsWorstCaseByteCharge()
    {
        var (_,_,job)=await Opening();var worker=Guid.NewGuid();var claimed=(await Work().ClaimAsync(worker))!;var work=Work();
        var n=await work.DispatchAsync(worker,claimed,"identity",Encoding.UTF8.GetBytes("{\"method\":\"server_info\"}"),CancellationToken.None);
        await Assert.ThrowsAsync<SqlException>(()=>work.RecordAsync(worker,claimed,n,new byte[2097153],null,CancellationToken.None));
        await work.RecordAsync(worker,claimed,n,null,"TransportFailure",CancellationToken.None);
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        Assert.Equal(2097152,await admin.ExecuteScalarAsync<int>("SELECT ChargedBytes FROM opening.Job WHERE JobId=@id",new{id=job.JobId}));await Finish(worker,claimed);
    }
    private sealed class CancelOpeningTransport(CancellationTokenSource stop):IOfflineOpeningTransport
    {
        public string Endpoint=>"offline://cancellation";
        public Task<byte[]> SendAsync(byte[] request,CancellationToken token){stop.Cancel();token.ThrowIfCancellationRequested();throw new InvalidOperationException("Cancellation expected.");}
    }
    [Fact]
    public async Task OpeningCancellationRetainsDispatchChargeAndTerminalReceipt()
    {
        var (actor,wallet,job)=await Opening();using var stop=new CancellationTokenSource();var transport=new CancelOpeningTransport(stop);
        Assert.True(await new OpeningWorker(Work(),new XrplOpeningReader(transport.Endpoint),transport).RunOnceAsync(Guid.NewGuid(),stop.Token));
        var result=JsonSerializer.Deserialize<OpeningResult>(Assert.Single(await Openings().ReadAsync(actor,wallet.WalletId)).Result!)!;
        Assert.False(result.Complete);Assert.Equal("CancelledOrTimeout",result.Outcome);
        await using var admin=await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync();
        Assert.Equal((1,2097152),await admin.QuerySingleAsync<(int,int)>("SELECT Attempts,ChargedBytes FROM opening.Job WHERE JobId=@id",new{id=job.JobId}));
    }
    [Theory]
    [InlineData("GRANT SELECT ON opening.Job TO AvklareOpeningWorker", "REVOKE SELECT ON opening.Job FROM AvklareOpeningWorker")]
    [InlineData("ALTER ROLE db_datareader ADD MEMBER Mission017OpeningWorker", "ALTER ROLE db_datareader DROP MEMBER Mission017OpeningWorker")]
    [InlineData("CREATE INDEX Mission017Unexpected ON opening.Job(CreatedUtc)", "DROP INDEX Mission017Unexpected ON opening.Job")]
    [InlineData("ALTER TABLE opening.Terminal DROP CONSTRAINT CK_OpeningResultHash; ALTER TABLE opening.Terminal ADD CONSTRAINT CK_OpeningResultHash CHECK((Result IS NULL AND ResultHash IS NULL AND Complete=0 OR Result IS NOT NULL) AND ResultHash=HASHBYTES('SHA2_256',Result))", "ALTER TABLE opening.Terminal DROP CONSTRAINT CK_OpeningResultHash; ALTER TABLE opening.Terminal ADD CONSTRAINT CK_OpeningResultHash CHECK((Result IS NULL AND ResultHash IS NULL AND Complete=0) OR (Result IS NOT NULL AND ResultHash=HASHBYTES('SHA2_256',Result)))")]
    public async Task OpeningIndependentPermissionAndCatalogDriftFailClosed(string change, string restore)
    {
        await using var admin = await SqlFoundation.Migration(SqlFoundation.WebDatabase).OpenMigrationAsync(); await admin.ExecuteAsync(change);
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => OpeningRuntime(true).OpenAsync()); }
        finally { await admin.ExecuteAsync(restore); }
    }
}
