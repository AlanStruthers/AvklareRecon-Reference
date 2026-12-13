using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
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
    private static readonly JsonSerializerOptions BindingJson = new(JsonSerializerDefaults.Web);
    private const string MetadataXrp = """{"StartEvidence":"start","EndEvidence":"end","AccountName":"Fixture","AccountCode":"AC","AssetCode":"XRP","Version":1,"DecimalPlaces":5}""";
    private const string FixtureA = "https://fixture-a.invalid/";
    private const string FixtureB = "https://fixture-b.invalid/";

    [SqlFact]
    public async Task BoundDeterministicIssuanceFreezesEvidenceForTwoAssets()
    {
        var (proof, verification, statement) = await BoundFixtureAsync();
        var operation = Guid.NewGuid();
        var store = new SqlReconciliationBindingStore(_database);
        var results = await Task.WhenAll(store.PublishFixtureAsync(operation, verification, proof, Ct),
            store.PublishFixtureAsync(operation, verification, proof, Ct));
        Assert.All(results, result => { Assert.True(result.Eligible); Assert.Equal(operation, result.OperationId); });
        Assert.Equal(2, await _lease.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM binding.Asset WHERE OperationId=@operation", new { operation }));
        await Assert.ThrowsAsync<SqlException>(() => IssueDirectAsync(statement));
        await IssueBoundAsync(operation, statement);
        await IssueBoundAsync(operation, statement);
        var snapshot = await Statements.ReadAsync(statement.OperationId, Ct);
        Assert.Equal(operation,snapshot.BindingAssessmentId);
        Assert.Equal("DeterministicBoundFixture",snapshot.ClassificationReason);
        Assert.Equal(proof.Assets[0].ReconciliationId, snapshot.Request.ReconciliationId);
        Assert.Equal(Q("-0.00001"), snapshot.Entries.Single().Movement.Quantity);
        Assert.Equal(operation, await _lease.ExecuteScalarAsync<Guid>("""
            SELECT OperationId FROM binding.StatementEvidence WHERE StatementId=@StatementId
            """, new { StatementId = statement.OperationId }));
        var immutable = await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync(
            "UPDATE binding.Assessment SET Eligible=0 WHERE OperationId=@operation", new { operation }));
        Assert.Equal(51507, immutable.Number);
        var conflict = await Assert.ThrowsAsync<SqlException>(() =>
            store.PublishFixtureAsync(operation, verification, proof with { Account = proof.Account + "x" }, Ct));
        Assert.Equal(51502, conflict.Number);

        var reverification = Guid.NewGuid();
        var linked = await store.PublishFixtureAsync(reverification, verification, proof, Ct, operation);
        Assert.True(linked.Eligible);
        Assert.Equal(operation, await _lease.ExecuteScalarAsync<Guid>(
            "SELECT ParentOperationId FROM binding.Lineage WHERE OperationId=@reverification", new { reverification }));
        await store.PublishFixtureAsync(reverification, verification, proof, Ct, operation);
        var alternateParent = Guid.NewGuid();
        await store.PublishFixtureAsync(alternateParent, verification, proof, Ct);
        Assert.Equal(51502, (await Assert.ThrowsAsync<SqlException>(() =>
            store.PublishFixtureAsync(reverification, verification, proof, Ct, alternateParent))).Number);
    }

    [SqlFact]
    public async Task BoundEligibilityRejectsMismatchedEvidenceAndRollsBackAtomicPublication()
    {
        var (proof, verification, statement) = await BoundFixtureAsync();
        var native = proof.Assets[0];
        var issued = proof.Assets[1];
        var store = new SqlReconciliationBindingStore(_database);
        foreach (var invalid in new[]
        {
            proof with { Network = "mission013-fixture-reset" }, proof with { Account = "wrong" }, proof with { Last = 102 },
            proof with { Headers = [proof.Headers[0], proof.Headers[1] with { Hash = new('A',64) }] },
            proof with { Headers = [proof.Headers[0], proof.Headers[1] with { TransactionRoot = new('A',64) }] },
            proof with { Records = [proof.Records[0]] }, // omitting the zero-movement record still fails
            proof with { Records = [proof.Records[0] with { TransactionIndex = 9 },proof.Records[1]] },
            proof with { Assets = [native] },
            proof with { Assets = [native, issued with { Issuer = "wrong-issuer" }] },
            proof with { Assets = [native with { Movements = [native.Movements[0] with { Quantity = "-0.000011" }] }, issued] },
            proof with { Assets = [native with { Movements = [] }, issued] },
            proof with { Assets = [native with { Opening = native.Opening with { Hash = new('A',64) } }, issued] },
            proof with { Assets = [native with { Opening = native.Opening with { Sources = [] } }, issued] },
            proof with { Assets = [native with { Opening = native.Opening with { EvidenceId = "wrong" } }, issued] },
            proof with { Assets = [native with { Closing = native.Closing with { Quantity = "0" } }, issued] }
        })
        {
            var attempt = Guid.NewGuid();
            var error = await Assert.ThrowsAsync<SqlException>(() => store.PublishFixtureAsync(attempt, verification, invalid, Ct));
            Assert.InRange(error.Number, 51503, 51505);
            Assert.Equal(0, await AssessmentCountAsync(attempt));
        }
        var absent = await Assert.ThrowsAsync<SqlException>(() =>
            store.PublishFixtureAsync(Guid.NewGuid(), Guid.NewGuid(), proof, Ct));
        Assert.Equal(51500, absent.Number);
        Assert.Equal(51506, (await Assert.ThrowsAsync<SqlException>(() =>
            IssueBoundAsync(Guid.NewGuid(), statement))).Number);
        Assert.False(await Statements.IsActiveAsync(statement.OperationId, Ct));

        var operation = Guid.NewGuid();
        await _lease.ExecuteAsync($"""
            CREATE TRIGGER binding.IntegrationRejectAsset ON binding.Asset AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE OperationId='{operation:D}')
                    THROW 51509,'Integration asset rollback probe.',1;
            END;
            """);
        try
        {
            Assert.Equal(51509, (await Assert.ThrowsAsync<SqlException>(() =>
                store.PublishFixtureAsync(operation, verification, proof, Ct))).Number);
            Assert.Equal(0, await AssessmentCountAsync(operation));
        }
        finally { await _lease.ExecuteAsync("DROP TRIGGER binding.IntegrationRejectAsset"); }
    }

    [SqlFact]
    public async Task ReverificationCannotLinkAcrossDifferentLedgerHistoryIdentity()
    {
        var (parentProof,parentVerification,_) = await BoundFixtureAsync();
        var (childProof,childVerification,_) = await BoundFixtureAsync();
        var store = new SqlReconciliationBindingStore(_database);
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        await store.PublishFixtureAsync(parent,parentVerification,parentProof,Ct);
        await Assert.ThrowsAsync<SqlException>(() => store.PublishFixtureAsync(child,childVerification,
            childProof,Ct,parent));
        Assert.Equal(0,await AssessmentCountAsync(child));
        Assert.Equal(0,await _lease.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM binding.Lineage WHERE OperationId=@child",new { child }));
    }

    [SqlFact]
    public async Task SqlRuntimeCannotPromoteLiveCaptureOrInvokeFixtureIssuance()
    {
        var network = new SourceNetworkId("xrpl", $"testnet-1-session-{Guid.NewGuid():N}");
        var scope = ScopeFor(network, Scope.AccountAsset.Account.Value);
        var run = await Store.StartAsync(scope, null, Ct);
        // Model a legacy row created before the source gate, without altering any existing run.
        await _lease.ExecuteAsync("UPDATE capture.Run SET IndependentReference=@reference WHERE RunId=@run",
            new { run, reference = Key("legacy-forged") });
        await Store.AppendPageAsync(run, 1, Page([]), Ct);
        await Store.FinalizeAsync(run, Ct);
        Assert.Equal(VerificationStatus.Unknown, (await Store.ReadHistoryAsync(run, Ct)).Coverage!.SourceRecordSet);
        Assert.Equal(0, await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM capture.CaptureCheckpoint WHERE RunId=@run", new { run }));

        await _lease.ExecuteAsync("""
            CREATE USER Mission013RuntimeProbe WITHOUT LOGIN;
            ALTER ROLE AvklareCaptureRuntime ADD MEMBER Mission013RuntimeProbe;
            ALTER ROLE AvklareStatementRuntime ADD MEMBER Mission013RuntimeProbe;
            ALTER ROLE AvklareBindingRuntime ADD MEMBER Mission013RuntimeProbe;
            """);
        try
        {
            await _lease.ExecuteAsync("EXECUTE AS USER='Mission013RuntimeProbe'");
            try
            {
                foreach (var source in new[] { "xrpl", "offline-fixture", "fixture" })
                {
                    var rejected = await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync("""
                        DECLARE @expected capture.RecordKeys;
                        EXEC capture.StartRun @id,@source,@network,@account,@currency,0x,101,103,@reference,@expected;
                        """, new { id = Guid.NewGuid(), source = Key(source), network = Key(network.Network),
                            account = Key(scope.AccountAsset.Account.Value), currency = Key("XRP"), reference = Key("synthetic") }));
                    Assert.Equal(51000, rejected.Number);
                }
                Assert.Equal(51009, (await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync("""
                    DECLARE @observations capture.BalanceObservations;
                    EXEC capture.SaveReconciliation @id,@run,2,0,1,0,@observations,NULL,NULL,N'0',N'0',N'0';
                    """, new { id = Guid.NewGuid(), run }))).Number);
                var request = StatementRequestFor(scope, Guid.NewGuid());
                Assert.Equal(51206, (await Assert.ThrowsAsync<SqlException>(() => IssueDirectAsync(request))).Number);
                Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => IssueBoundAsync(Guid.NewGuid(), request))).Number);
                Assert.Equal(51501, (await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync("binding.Publish", new
                {
                    OperationId = Guid.NewGuid(), VerificationId = Guid.NewGuid(), Proof = "{}", Detail = (string?)null,
                    Digest = VerificationPublication.HashManifest("{}")
                }, commandType: CommandType.StoredProcedure))).Number);
                // The atomic lineage entry point rejects a missing parent before inspecting fixture proof permissions.
                Assert.Equal(51508, (await Assert.ThrowsAsync<SqlException>(() => _lease.ExecuteAsync(
                    "binding.PublishReverification", new
                    {
                        OperationId = Guid.NewGuid(), VerificationId = Guid.NewGuid(), ParentOperationId = Guid.NewGuid(),
                        Proof = "{}", Digest = VerificationPublication.HashManifest("{}")
                    }, commandType: CommandType.StoredProcedure))).Number);
            }
            finally { await _lease.ExecuteAsync("REVERT"); }
        }
        finally { await _lease.ExecuteAsync("DROP USER Mission013RuntimeProbe"); }
    }

    private Task<int> AssessmentCountAsync(Guid operation) => _lease.ExecuteScalarAsync<int>(
        "SELECT COUNT(*) FROM binding.Assessment WHERE OperationId=@operation", new { operation });

    private Task IssueBoundAsync(Guid assessment, StatementRequest request) =>
        _lease.ExecuteAsync("binding.IssueFixture", new
        {
            AssessmentId = assessment, StatementId = request.OperationId, request.ReconciliationId,
            PeriodStart = request.Period.Start, PeriodEnd = request.Period.End, Metadata = MetadataXrp
        }, commandType: CommandType.StoredProcedure);

    private async Task<(ReconciliationBindingProof Proof, Guid VerificationId, StatementRequest Statement)> BoundFixtureAsync()
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","financial-binding.json"), Ct);
        using var document = JsonDocument.Parse(bytes);
        var input = document.RootElement;
        var network = new SourceNetworkId("offline-fixture", $"mission013-fixture-{Guid.NewGuid():N}");
        var account = new AccountId(network,input.GetProperty("account").GetString()!);
        var issuer = input.GetProperty("issuer").GetString()!;
        var headers = input.GetProperty("headers").Deserialize<XrplExperimentLedger[]>(BindingJson)!;
        var pinned = headers.Select(header => new BindingHeader(header.Ledger,header.Hash,header.ParentHash,header.TransactionRoot)).ToArray();
        var rows = input.GetProperty("transactions");
        var authenticated = XrplLedgerExperiment.AuthenticateLedger(rows,headers[1],Ct);
        Assert.Throws<FormatException>(() => XrplLedgerExperiment.AuthenticateLedger(rows,
            headers[1] with { TransactionRoot = new string('A',64) },Ct));
        var mapped = authenticated.Select((record,index) => XrplAuthenticatedMapper.Map(network,record,
            rows[index].Deserialize<XrplDecodedFinancialRecord>(BindingJson)!)).ToArray();
        Assert.Empty(mapped[1].Movements);
        var sourceSessions = new[] { $"testnet-1-session-{Guid.NewGuid():N}", $"testnet-1-session-{Guid.NewGuid():N}" };
        var trust = XrplHeaderTrust.Assess(101,101,[new(FixtureA,sourceSessions[0],1,headers),
            new(FixtureB,sourceSessions[1],1,headers)],FixtureQualification);
        Assert.Equal("corroborated",trust.Trust);
        var proofRecords = authenticated.Select((record,index) => new BindingRecord(record.Record.Id,record.Record.Ledger,
            record.LedgerHash,mapped[index].TransactionIndex,HashBlob(record.Transaction),HashBlob(record.Metadata))).ToArray();
        var assets = new List<BindingAsset>();
        var statements = new List<StatementRequest>();
        foreach (var asset in new[] { AssetId.Native(network,"XRP"),AssetId.Issued(network,"USD",issuer) })
        {
            var scope = new ReconciliationScope(new AccountAsset(account,asset),new SequenceInterval(101,101));
            var opening = await FixtureBalanceAsync(scope.AccountAsset,headers[0],asset.IsNative ? "1000" : "10");
            var closing = await FixtureBalanceAsync(scope.AccountAsset,headers[1],asset.IsNative ? "990" : "8");
            var postings = mapped.Select(item => new RecordPosting(item.Record,item.RawJson,item.Movements)).ToArray();
            var manifest = new IndependentManifest(new EvidenceId(network,"isolated-synthetic-index"),
                postings.Select(posting => posting.Record.Id).ToArray());
            var run = await new DurableCapture(Store,new OfflinePages(Page(postings) with { ReturnedInterval = scope.Interval }))
                .CaptureAsync(scope,manifest,cancellationToken: Ct);
            var (reconciliation, result) = await new DurableReconciliation(Store,
                new StatementBalances(opening.Observation,closing.Observation)).ReconcileAsync(run,Ct);
            var binding = new BindingAsset(reconciliation,asset.Currency,asset.Issuer,ToBinding(opening),ToBinding(closing),
                mapped.SelectMany(tx => tx.Movements).Where(movement => movement.Id.AccountAsset == scope.AccountAsset)
                    .Select(movement => new BindingMovement(movement.Id.Evidence.Value,movement.Id.Component,movement.Quantity.ToString())).ToArray());
            ReconciliationEvidenceBinding.VerifyAsset(result.Capture,binding,proofRecords,pinned);
            assets.Add(binding);
            statements.Add(StatementRequestFor(scope,reconciliation));
        }
        var proof = new ReconciliationBindingProof(network.Network,account.Value,101,101,pinned,proofRecords,assets.ToArray());
        var verification = Guid.NewGuid();
        var payloads = new[] { VerificationPayload.Create(1,"report",[1]),VerificationPayload.Create(2,"report",[2]),
            VerificationPayload.Create(3,"response",bytes),VerificationPayload.Create(4,"replay",[3]) };
        var verificationManifest = JsonSerializer.Serialize(new
        {
            version=1,operationId=verification,session=verification,networkId=1,first=101,last=101,
            policy="deterministic-test-v1",trust=trust.Trust,outcome="completed",coverage="complete",
            startedUtc="2026-11-26T00:00:00Z",finishedUtc="2026-11-26T00:00:01Z",accounts=new[] { account.Value },
            fixtureBinding = new { proof.Network, proof.Headers, proof.Records },
            endpoints = new[] { FixtureA,FixtureB }.Select((endpoint,index) => new
            {
                endpoint,session=sourceSessions[index],FixtureQualification(endpoint)!.Operator,FixtureQualification(endpoint)!.Backend
            }),
            toolchain=new { version=1 },
            files=payloads.Select(row => new { row.Ordinal,row.Kind,row.ByteLength,sha256=Convert.ToHexString(row.Sha256),name=$"file-{row.Ordinal}" })
        },BindingJson);
        await new SqlVerificationStore(_database).PublishAsync(new(verification,verificationManifest,
            VerificationPublication.HashManifest(verificationManifest),payloads),Ct);
        return (proof, verification, statements[0]);
    }

    private static Task<XrplCorroboratedBalance> FixtureBalanceAsync(AccountAsset scope, XrplExperimentLedger header, string amount)
    {
        var account = scope.Account.Value;
        var issuer = scope.Asset.Issuer;
        var method = issuer is null ? "account_info" : "account_lines";
        var parameters = new Dictionary<string,object> { ["account"]=account,["ledger_hash"]=header.Hash,["api_version"]=2 };
        if (issuer is not null) parameters["peer"]=issuer;
        var request = JsonSerializer.Serialize(new { method,@params=new[] { parameters } });
        var result = new Dictionary<string,object> { ["status"]="success",["validated"]=true,
            ["ledger_index"]=header.Ledger,["ledger_hash"]=header.Hash };
        if (issuer is null) result["account_data"]=new { Account=account,Balance=amount,OwnerCount=0 };
        else
        {
            result["account"]=account;
            result["lines"]=new[] { new { account=issuer,currency=scope.Asset.Currency,balance=amount } };
        }
        var response = JsonSerializer.Serialize(new { result });
        XrplBalanceTranscript Transcript(string endpoint) => new(endpoint,Guid.NewGuid().ToString("N"),[new(request,response)]);
        return XrplBalanceCorroboration.VerifyAsync(scope,header,Transcript(FixtureA),Transcript(FixtureB),FixtureQualification,Ct);
    }

    private static BindingBalance ToBinding(XrplCorroboratedBalance value) =>
        new(value.Observation.Sequence,value.LedgerHash,value.Observation.Quantity.ToString(),value.Observation.Evidence.Value,
            value.Transcripts.Select(transcript =>
            {
                var qualification = FixtureQualification(transcript.Endpoint)!;
                return new BindingBalanceSource(transcript.Endpoint,qualification.Operator,qualification.Backend,transcript.Session,
                    value.LedgerHash,value.Observation.Quantity.ToString(),value.EvidenceStatus.ToString(),transcript.Exchanges);
            }).ToArray());

    private static XrplOperatorQualification? FixtureQualification(string endpoint) =>
        endpoint is FixtureA or FixtureB ? new(endpoint,"backend-"+endpoint,"explicit isolated deterministic test") : null;

    private static string HashBlob(string hex) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(hex)));
}
