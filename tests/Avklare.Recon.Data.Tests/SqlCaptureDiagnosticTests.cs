using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed partial class SqlCaptureTests
{
    [SqlFact]
    public async Task OperationalDiagnosticBindsSealedCaptureAndReverifiesWithoutPromotion()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync();
        var store=new SqlReconciliationBindingStore(_database);
        var parent=Guid.NewGuid();
        var published=await store.PublishCaptureDiagnosticAsync(parent,verification,diagnostic,Ct);
        Assert.False(published.Eligible);
        Assert.Equal("Matched",diagnostic.FinancialBinding);
        Assert.All(diagnostic.Assets,a => Assert.Equal("Unknown",a.Balance));
        Assert.Equal(2,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.DiagnosticCapture WHERE OperationId=@parent",new{parent}));
        Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.Asset WHERE OperationId=@parent",new{parent}));
        var child=Guid.NewGuid();
        var attempts=await Task.WhenAll(store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,parent),
            store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,parent));
        Assert.All(attempts,a=>Assert.False(a.Eligible));
        Assert.Equal(parent,await _lease.ExecuteScalarAsync<Guid>("SELECT ParentOperationId FROM binding.Lineage WHERE OperationId=@child",new{child}));
        var request=StatementRequestFor(new ReconciliationScope(new(new(new("xrpl",diagnostic.Network),diagnostic.Account),
            AssetId.Native(new("xrpl",diagnostic.Network),"XRP")),new(diagnostic.First,diagnostic.Last)),diagnostic.Assets[0].ReconciliationId);
        await Assert.ThrowsAsync<SqlException>(()=>IssueBoundAsync(parent,request));
        await Assert.ThrowsAsync<SqlException>(()=>IssueDirectAsync(request));
        Assert.False(await Statements.IsActiveAsync(request.OperationId,Ct));
        Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM capture.CaptureCheckpoint WHERE RunId=@run",new{run=diagnostic.Assets[0].RunId}));
        await Assert.ThrowsAsync<SqlException>(()=>_lease.ExecuteAsync("UPDATE binding.DiagnosticCapture SET RunId=RunId WHERE OperationId=@parent",new{parent}));
        Assert.Equal(51502,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(parent,verification,diagnostic,Ct,child))).Number);
        Assert.Equal(51502,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct))).Number);
        Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(parent,verification,diagnostic,Ct,parent))).Number);
    }

    [SqlFact]
    public async Task DiagnosticSqlRejectsFalseMatchesCorruptionAndConflictingIdentity()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync();
        var store=new SqlReconciliationBindingStore(_database);
        foreach(var invalid in new[]
        {
            diagnostic with { Account="wrong" },diagnostic with { Network=diagnostic.Network+"reset" },
            diagnostic with { Last=102 },diagnostic with { Headers=[diagnostic.Headers[0],diagnostic.Headers[1] with { Hash=new('F',64) }] },
            diagnostic with { Records=[diagnostic.Records[0]] },
            diagnostic with { Records=[diagnostic.Records[0] with { TransactionSha256=new('F',64) },diagnostic.Records[1]] },
            diagnostic with { Records=[diagnostic.Records[0] with { TransactionIndex=9 },diagnostic.Records[1]] },
            diagnostic with { Movements=diagnostic.Movements.Select((m,i)=>i==0?m with { Quantity="7" }:m).ToArray() },
            diagnostic with { Movements=[] },diagnostic with { SourceTrust="corroborated" },
            diagnostic with { HistoryCompleteness="complete" },diagnostic with { Unresolved=["unsupported"] },
            diagnostic with { Assets=[diagnostic.Assets[0] with { Balance="Agree",BalanceAnchors="Matched" }] }
        })
        {
            var operation=Guid.NewGuid();
            Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(operation,verification,invalid,Ct))).Number);
            Assert.Equal(0,await AssessmentCountAsync(operation));
        }
        var parent=Guid.NewGuid();
        await store.PublishCaptureDiagnosticAsync(parent,verification,diagnostic,Ct);
        var (different,otherVerification)=await DiagnosticFixtureAsync();
        var failed=Guid.NewGuid();
        Assert.Equal(51508,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(failed,otherVerification,different,Ct,parent))).Number);
        Assert.Equal(0,await AssessmentCountAsync(failed));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.PublishDiagnosticAsync(Guid.NewGuid(),verification,new{},Ct,parent));
        Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishDiagnosticAsync(Guid.NewGuid(),verification,diagnostic,Ct))).Number);
        var unbound=Guid.NewGuid();
        Assert.False((await store.PublishDiagnosticAsync(unbound,verification,new{binding="unbound"},Ct)).Eligible);
        Assert.Equal(51508,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(Guid.NewGuid(),verification,diagnostic,Ct,unbound))).Number);
    }

    [SqlFact]
    public async Task FixtureLineageRejectsRetrospectiveParentingAndReciprocalCalls()
    {
        var (proof,verification,_)=await BoundFixtureAsync();
        var store=new SqlReconciliationBindingStore(_database);
        var a=Guid.NewGuid(); var b=Guid.NewGuid(); var c=Guid.NewGuid();
        await store.PublishFixtureAsync(a,verification,proof,Ct);
        await store.PublishFixtureAsync(b,verification,proof,Ct);
        var results=await Task.WhenAll(TryLink(a,b),TryLink(b,a));
        Assert.All(results,error=>Assert.Equal(51502,error));
        await store.PublishFixtureAsync(c,verification,proof,Ct,a);
        var d=Guid.NewGuid();
        await store.PublishFixtureAsync(d,verification,proof,Ct,c);
        Assert.Equal(51502,await TryLink(a,d));
        await store.PublishFixtureAsync(c,verification,proof,Ct,a);
        Assert.Equal(51502,await TryLink(c,b));
        Assert.Equal(51508,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishFixtureAsync(Guid.NewGuid(),verification,proof,Ct,Guid.NewGuid()))).Number);
        Assert.Equal(51508,await TryLink(a,a));
        Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.Lineage WHERE OperationId IN (@a,@b)",new{a,b}));
        async Task<int> TryLink(Guid child,Guid parent)
        {
            try { await store.PublishFixtureAsync(child,verification,proof,Ct,parent); return 0; }
            catch(SqlException error) { return error.Number; }
        }
    }

    [SqlFact]
    public async Task DiagnosticRuntimeCanPublishButCannotUseFixtureCoreOrWriteTables()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync();
        var (proof,fixtureVerification,_)=await BoundFixtureAsync();
        var fixtureParent=Guid.NewGuid();
        await new SqlReconciliationBindingStore(_database).PublishFixtureAsync(fixtureParent,fixtureVerification,proof,Ct);
        await _lease.ExecuteAsync("CREATE USER Mission013DiagnosticProbe WITHOUT LOGIN; ALTER ROLE AvklareBindingRuntime ADD MEMBER Mission013DiagnosticProbe;");
        try
        {
            await _lease.ExecuteAsync("EXECUTE AS USER='Mission013DiagnosticProbe'");
            try
            {
                var input=await _lease.QuerySingleAsync<string>("binding.ReadCapture",new{diagnostic.Assets[0].ReconciliationId},commandType:CommandType.StoredProcedure);
                Assert.Contains(diagnostic.Assets[0].RunId.ToString(),input,StringComparison.OrdinalIgnoreCase);
                var detail=JsonSerializer.Serialize(diagnostic,BindingJson);
                var parent=Guid.NewGuid(); var child=Guid.NewGuid();
                await Publish(parent,null); await Publish(child,parent);
                var fixtureProof=JsonSerializer.Serialize(proof,BindingJson);
                Assert.Equal(51501,(await Assert.ThrowsAsync<SqlException>(()=>_lease.ExecuteAsync("binding.PublishReverification",
                    new {OperationId=Guid.NewGuid(),VerificationId=fixtureVerification,ParentOperationId=fixtureParent,Proof=fixtureProof,Digest=VerificationPublication.HashManifest(fixtureProof)},
                    commandType:CommandType.StoredProcedure))).Number);
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>_lease.ExecuteAsync("binding.PublishCore",new {OperationId=Guid.NewGuid(),VerificationId=verification,Proof=(string?)null,Detail=detail,Digest=VerificationPublication.HashManifest(detail)},commandType:CommandType.StoredProcedure))).Number);
                Assert.Equal(229,(await Assert.ThrowsAsync<SqlException>(()=>_lease.ExecuteAsync("DELETE FROM binding.DiagnosticCapture WHERE OperationId=@parent",new{parent}))).Number);
                async Task Publish(Guid operation,Guid? predecessor)
                {
                    var result=await _lease.QuerySingleAsync<PublishedReconciliationBinding>("binding.PublishCaptureDiagnostic",
                        new{OperationId=operation,VerificationId=verification,Detail=detail,Digest=VerificationPublication.HashManifest(detail),ParentOperationId=predecessor},commandType:CommandType.StoredProcedure);
                    Assert.False(result.Eligible);
                }
            }
            finally { await _lease.ExecuteAsync("REVERT"); }
        }
        finally { await _lease.ExecuteAsync("DROP USER Mission013DiagnosticProbe"); }
    }

    [SqlFact]
    public async Task DiagnosticPublicationRollsBackAssessmentReferencesAndLineageTogether()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync();
        var store=new SqlReconciliationBindingStore(_database);
        var parent=Guid.NewGuid();var child=Guid.NewGuid();
        await store.PublishCaptureDiagnosticAsync(parent,verification,diagnostic,Ct);
        await _lease.ExecuteAsync($"CREATE TRIGGER binding.IntegrationRejectDiagnostic ON binding.DiagnosticCapture AFTER INSERT AS BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE OperationId='{child:D}') THROW 51529,'Diagnostic rollback probe.',1; END;");
        try
        {
            Assert.Equal(51529,(await Assert.ThrowsAsync<SqlException>(()=>store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,parent))).Number);
            Assert.Equal(0,await AssessmentCountAsync(child));
            Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.Lineage WHERE OperationId=@child",new{child}));
        }
        finally { await _lease.ExecuteAsync("DROP TRIGGER binding.IntegrationRejectDiagnostic"); }
    }

    private async Task<(CaptureDiagnostic Diagnostic,Guid Verification)> DiagnosticFixtureAsync(string balanceMode="unavailable")
    {
        using var document=JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","financial-binding.json"),Ct));
        var fixture=document.RootElement;
        var account=fixture.GetProperty("account").GetString()!;
        var network=new SourceNetworkId("xrpl","testnet-1-session-"+Guid.NewGuid().ToString("N"));
        var pins=fixture.GetProperty("headers").Deserialize<BindingHeader[]>(BindingJson)!;
        var rows=fixture.GetProperty("transactions");
        var header=fixture.GetProperty("headers").Deserialize<XrplExperimentLedger[]>(BindingJson)!;
        var authenticated=XrplLedgerExperiment.AuthenticateLedger(rows,header[1],Ct);
        var mapped=authenticated.Select((r,i)=>XrplAuthenticatedMapper.Map(network,r,rows[i].Deserialize<XrplDecodedFinancialRecord>(BindingJson)!)).ToArray();
        var raw=JsonSerializer.Serialize(new{networkId=1,session=network.Network,endpoint=XrplTestnetTransport.RippleEndpoint,
            headers=pins.Select(h=>JsonSerializer.Serialize(new{result=new{ledger_index=h.Ledger,ledger_hash=h.Hash,ledger=new{parent_hash=h.ParentHash,transaction_hash=h.TransactionRoot}}}))});
        var inputs=new List<DiagnosticCaptureInput>();
        foreach(var asset in new[]{AssetId.Native(network,"XRP"),AssetId.Issued(network,"USD",fixture.GetProperty("issuer").GetString()!)})
        {
            var scope=new ReconciliationScope(new(new(network,account),asset),new(101,101));
            var run=await Store.StartAsync(scope,null,Ct);
            await Store.AppendPageAsync(run,1,new(raw,null,null,scope.Interval,[],mapped.Select(m=>m.Record.Id).ToArray(),[]),Ct);
            foreach(var m in mapped) await Store.PostAsync(run,new(m.Record,m.RawJson,m.Movements),Ct);
            await Store.FinalizeAsync(run,Ct);
            var capture=await Store.ReadHistoryAsync(run,Ct);
            var reconciliation=Guid.NewGuid();
            var opening=balanceMode is "unavailable" or "closing-only" ? null : await DiagnosticBalanceAsync(scope.AccountAsset,pins[0],asset.IsNative ? Q("1") : Q("10"));
            var total=Reconciliation.Calculate(capture,null,null).Balance.CapturedMovementTotal;
            var closing=balanceMode is "unavailable" or "opening-only" ? null : await DiagnosticBalanceAsync(scope.AccountAsset,pins[1],
                (asset.IsNative ? Q("1") : Q("10"))+total+(balanceMode=="disagree" ? Q("1") : Q("0")));
            var openingPayload=opening?.Payload;
            var closingPayload=closing?.Payload;
            if(balanceMode=="rejected-opening") openingPayload=openingPayload!.Replace(pins[0].Hash,new string('F',64),StringComparison.Ordinal);
            if(balanceMode=="rejected-closing") closingPayload=closingPayload!.Replace(pins[1].Hash,new string('F',64),StringComparison.Ordinal);
            await Store.SaveReconciliationAsync(reconciliation,run,Reconciliation.Calculate(capture,opening?.Observation,closing?.Observation),openingPayload,closingPayload,Ct);
            inputs.Add(await new SqlReconciliationBindingStore(_database).ReadCaptureAsync(reconciliation,Ct));
        }
        var records=authenticated.Select((r,i)=>new BindingRecord(r.Record.Id,r.Record.Ledger,r.LedgerHash,mapped[i].TransactionIndex,HashBlob(r.Transaction),HashBlob(r.Metadata))).ToArray();
        var movements=mapped.SelectMany(m=>m.Movements).Where(m=>m.Id.AccountAsset.Account.Value==account)
            .Select(m=>new DiagnosticFinancialMovement(m.Id.Evidence.Value,m.Id.AccountAsset.Asset.Currency,m.Id.AccountAsset.Asset.Issuer,m.Id.Component,m.Quantity.ToString())).ToArray();
        var diagnostic=await XrplCaptureDiagnostic.AssessAsync(inputs.ToArray(),pins,records,movements,account,[],"unknown","attested","test-decoder","test-model","test-lock",Ct);
        var operation=Guid.NewGuid();
        var report=JsonSerializer.SerializeToUtf8Bytes(new { experiment="xrpl-testnet-independent-ledger-v1",outcome="Completed",boundariesRechecked=true,
            networkId=1,first=101,last=101,account,endpoint=XrplTestnetTransport.RippleEndpoint,session=network.Network,pinned=pins },BindingJson);
        var response=JsonSerializer.SerializeToUtf8Bytes(new { result=new { ledger=new { transactions=rows } } });
        var payloads=new[]{VerificationPayload.Create(1,"report",report),VerificationPayload.Create(2,"response",response),VerificationPayload.Create(3,"replay",[1])};
        var manifest=JsonSerializer.Serialize(new {version=1,operationId=operation,session=operation,networkId=1,first=101,last=101,policy="xrpl-testnet-v1",trust="attested",outcome="completed",coverage="unknown",failure=(string?)null,
            startedUtc="2026-11-26T00:00:00Z",finishedUtc="2026-11-26T00:00:01Z",accounts=new[]{account},
            endpoints=new[]{new { endpoint=XrplTestnetTransport.RippleEndpoint,session=network.Network,headers=pins,result=new {transactionTree="MatchesRetainedHeaders",accounts=new[]{new {account,relevant=records.Select(r=>new{id=r.Id,ledger=r.Ledger}),unresolved=Array.Empty<object>()}}} }},
            toolchain=new {build="isolated diagnostic fixture",codec="2.11.0",model="fixture",classifier=new string('A',64),dependencyLock=new string('B',64)},
            files=payloads.Zip(new[]{"1/report.json","1/001-server_info.json","tools/fixture"},(p,name)=>new {ordinal=p.Ordinal,kind=p.Kind,byteLength=p.ByteLength,sha256=Convert.ToHexString(p.Sha256),name})},BindingJson);
        await new SqlVerificationStore(_database).PublishAsync(new(operation,manifest,VerificationPublication.HashManifest(manifest),payloads),Ct);
        return(diagnostic,operation);
    }

    private sealed record DiagnosticBalanceFixture(BalanceObservation Observation,string Payload);

    private static async Task<DiagnosticBalanceFixture> DiagnosticBalanceAsync(AccountAsset scope,BindingHeader header,ExactQuantity amount)
    {
        var result=new Dictionary<string,object> { ["status"]="success",["validated"]=true,["ledger_index"]=header.Ledger,["ledger_hash"]=header.Hash };
        if(scope.Asset.IsNative) result["account_data"]=new { Account=scope.Account.Value,Balance=amount.ToScaledInteger(6).ToString(System.Globalization.CultureInfo.InvariantCulture),OwnerCount=0 };
        else { result["account"]=scope.Account.Value;result["lines"]=new[]{new {account=scope.Asset.Issuer,currency=scope.Asset.Currency,balance=amount.ToString()}}; }
        var raw=JsonSerializer.Serialize(new { result });
        var read=await new XrplBalanceSource(new DiagnosticBalanceTransport(raw),new Dictionary<uint,string>{{(uint)header.Ledger,header.Hash}}).ReadAsync(scope,header.Ledger,Ct);
        return new(read.Observation!,JsonSerializer.Serialize(new {endpoint=XrplTestnetTransport.RippleEndpoint,ledger=header.Ledger,
            ledgerHash=header.Hash,status=read.Status.ToString(),responses=new[]{raw}}));
    }

    private sealed class DiagnosticBalanceTransport(string raw) : IXrplTransport
    {
        public Task<string> SendAsync(JsonObject request,CancellationToken token) { token.ThrowIfCancellationRequested();return Task.FromResult(raw); }
    }
}
