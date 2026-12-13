using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Avklare.Recon.Data.Tests;

public sealed partial class SqlCaptureTests
{
    [SqlFact]
    public async Task BalanceEvidenceStatesPreservePersistedExactResultsWithoutPromotingEligibility()
    {
        var store=new SqlReconciliationBindingStore(_database);
        foreach(var mode in new[]{"agree","disagree","opening-only","closing-only","unavailable","rejected-opening","rejected-closing"})
        {
            var (diagnostic,verification)=await DiagnosticFixtureAsync(mode);
            var operation=Guid.NewGuid();
            Assert.False((await store.PublishCaptureDiagnosticAsync(operation,verification,diagnostic,Ct)).Eligible);
            foreach(var asset in diagnostic.Assets)
            {
                var input=await store.ReadCaptureAsync(asset.ReconciliationId,Ct);
                Assert.NotNull(input.ReconciliationBalance);
                Assert.Equal(input.ReconciliationBalance.MovementTotal,asset.MovementTotal);
                var full=mode is "agree" or "disagree";
                Assert.Equal(full ? "Full" : mode=="unavailable" ? "Unavailable" : "Partial",asset.BalanceEvidence);
                Assert.Equal(full ? input.ReconciliationBalance.Status : "Unknown",asset.Balance);
                if(asset.OpeningUsable) Assert.Equal(input.ReconciliationBalance.CalculatedClosing,asset.CalculatedClosing);
                else Assert.Null(asset.CalculatedClosing);
                if(full) Assert.Equal(input.ReconciliationBalance.Difference,asset.Difference);
                else Assert.Null(asset.Difference);
            }
            var child=Guid.NewGuid();
            await Task.WhenAll(store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,operation),
                store.PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,operation));
            Assert.Equal(operation,await _lease.ExecuteScalarAsync<Guid>("SELECT ParentOperationId FROM binding.Lineage WHERE OperationId=@child",new{child}));
        }
    }

    [SqlFact]
    public async Task BindingRuntimeCannotForgeBalanceOutcomeOrExactSummaryWithValidObservations()
    {
        var failedOperations=new List<Guid>();
        foreach(var mode in new[]{"agree","disagree"})
        {
            var (diagnostic,verification)=await DiagnosticFixtureAsync(mode);
            var original=JsonSerializer.SerializeToNode(diagnostic,BindingJson)!.AsObject();
            var payloads=new List<string>();
            foreach(var field in new[]{"balance","balanceReasons","movementTotal","calculatedClosing","difference","balanceEvidence","openingUsable","closingUsable"})
            {
                var changed=original.DeepClone().AsObject();
                var asset=changed["assets"]![0]!.AsObject();
                asset[field]=field switch
                {
                    "balance"=>JsonValue.Create(mode=="agree" ? "Disagree" : "Agree"),
                    "balanceReasons"=>JsonValue.Create(mode=="agree" ? 4 : 0),
                    "balanceEvidence"=>JsonValue.Create("Partial"),
                    "openingUsable" or "closingUsable"=>JsonValue.Create(false),
                    _=>JsonValue.Create("999")
                };
                payloads.Add(changed.ToJsonString());
            }
            // A coordinated false Agree claim must also fail against a persisted disagreement.
            if(mode=="disagree")
            {
                var changed=original.DeepClone();var asset=changed["assets"]![0]!;
                asset["balance"]="Agree";asset["balanceReasons"]=0;asset["difference"]="0";
                asset["calculatedClosing"]=asset["closing"]!["quantity"]!.GetValue<string>();
                payloads.Add(changed.ToJsonString());
            }
            await AsBalanceRuntime(async()=>
            {
                foreach(var payload in payloads)
                {
                    var operation=Guid.NewGuid();failedOperations.Add(operation);
                    Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(operation,verification,payload))).Number);
                }
            });
        }
        foreach(var operation in failedOperations)
        {
            Assert.Equal(0,await AssessmentCountAsync(operation));
            Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.DiagnosticCapture WHERE OperationId=@operation",new{operation}));
            Assert.Equal(0,await _lease.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM binding.Lineage WHERE OperationId=@operation",new{operation}));
        }
    }

    [SqlFact]
    public async Task DiagnosticBalanceJsonRejectsNoncanonicalTypesDuplicatesAndNullSubstitutions()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync("agree");
        var original=JsonSerializer.SerializeToNode(diagnostic,BindingJson)!.AsObject();
        var malformed=new List<string>();
        void Asset(string field,JsonNode? value,bool remove=false)
        {
            var changed=original.DeepClone();var asset=changed["assets"]![0]!.AsObject();
            if(remove) asset.Remove(field);else asset[field]=value;
            malformed.Add(changed.ToJsonString());
        }
        foreach(var quantity in new[]{"1.0","-0","1e0","NaN"," 1","1 ","+1","١",new string('9',257),"0."+new string('1',129)}) Asset("movementTotal",JsonValue.Create(quantity));
        Asset("movementTotal",JsonValue.Create(1));Asset("movementTotal",null);Asset("movementTotal",null,remove:true);
        Asset("calculatedClosing",null);Asset("calculatedClosing",null,remove:true);Asset("calculatedClosing",new JsonArray());
        Asset("difference",new JsonObject());Asset("difference",null);Asset("difference",null,remove:true);
        Asset("openingUsable",JsonValue.Create("true"));Asset("openingUsable",JsonValue.Create(1));Asset("openingUsable",null);
        Asset("balanceReasons",JsonValue.Create("0"));Asset("balanceEvidence",JsonValue.Create("Full "));Asset("balance",JsonValue.Create("agree"));
        var text=original.ToJsonString();
        var total=original["assets"]![0]!["movementTotal"]!.ToJsonString();
        malformed.Add(text.Replace("\"movementTotal\":"+total,"\"movementTotal\":"+total+",\"movementTotal\":"+total,StringComparison.Ordinal));
        malformed.Add(text[..^1]+",\"version\":3}");
        var quantityText=original["assets"]![0]!["opening"]!["quantity"]!.ToJsonString();
        malformed.Add(text.Replace("\"quantity\":"+quantityText,"\"quantity\":"+quantityText+",\"quantity\":"+quantityText,StringComparison.Ordinal));
        var unknown=original.DeepClone();unknown["assets"]![0]!["unexpectedBalanceField"]=true;malformed.Add(unknown.ToJsonString());
        var operations=new List<Guid>();
        await AsBalanceRuntime(async()=>
        {
            foreach(var payload in malformed)
            {
                Assert.NotEqual(text,payload);
                var operation=Guid.NewGuid();operations.Add(operation);
                Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(operation,verification,payload))).Number);
            }
        });
        foreach(var operation in operations) Assert.Equal(0,await AssessmentCountAsync(operation));
        // Null still has to be an explicitly present field with the exact case-sensitive name.
        var (unavailable,otherVerification)=await DiagnosticFixtureAsync();
        foreach(var alias in new[]{"calculatedClosing ","CalculatedClosing"})
        {
            var changed=JsonSerializer.SerializeToNode(unavailable,BindingJson)!;
            var asset=changed["assets"]![0]!.AsObject();asset.Remove("calculatedClosing");asset[alias]=null;
            Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(Guid.NewGuid(),otherVerification,changed.ToJsonString()))).Number);
        }
    }

    [SqlFact]
    public async Task UnavailableEvidenceCannotSupplyCalculatedAmountsOrAgreement()
    {
        foreach(var mode in new[]{"opening-only","closing-only","unavailable","rejected-opening","rejected-closing"})
        {
            var (diagnostic,verification)=await DiagnosticFixtureAsync(mode);
            var original=JsonSerializer.SerializeToNode(diagnostic,BindingJson)!;
            foreach(var field in new[]{"balance","difference"}.Concat(diagnostic.Assets[0].OpeningUsable ? [] : new[]{"calculatedClosing"}))
            {
                var changed=original.DeepClone();changed["assets"]![0]![field]=field=="balance" ? "Agree" : "0";
                var operation=Guid.NewGuid();
                Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(operation,verification,changed.ToJsonString()))).Number);
                Assert.Equal(0,await AssessmentCountAsync(operation));
            }
        }
    }

    [SqlFact]
    public async Task HistoricalDiagnosticExactRetriesRemainImmutableAndCannotCreateNewLegacyAssessments()
    {
        var (diagnostic,verification)=await DiagnosticFixtureAsync();
        // Simulate one pre-015 row in new, mission-owned scope, including a previously accepted false total.
        var historical=JsonSerializer.SerializeToNode(diagnostic,BindingJson)!;
        historical["kind"]="capture-diagnostic-v2";historical["version"]=2;historical["assets"]![0]!["movementTotal"]="999";
        var detail=historical.ToJsonString();var operation=Guid.NewGuid();
        await _lease.ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            INSERT binding.Assessment(OperationId,VerificationId,Eligible,Reason,Evidence,Digest)
                VALUES(@operation,@verification,0,'OperationalCorroborationUnavailable',@detail,@digest);
            INSERT binding.DiagnosticCapture(OperationId,ReconciliationId,RunId,OpeningId,ClosingId)
                SELECT @operation,r.ReconciliationId,r.RunId,r.OpeningId,r.ClosingId
                FROM OPENJSON(@detail,'$.assets') WITH(Id uniqueidentifier '$.reconciliationId') j JOIN capture.Reconciliation r ON r.ReconciliationId=j.Id;
            COMMIT;
            """,new{operation,verification,detail,digest=VerificationPublication.HashManifest(detail)});
        await AsBalanceRuntime(async()=>
        {
            Assert.False((await PublishBalanceRaw(operation,verification,detail)).Eligible);
            Assert.False((await PublishBalanceRaw(operation,verification,detail)).Eligible);
            Assert.Equal(51502,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(operation,verification,detail,Guid.NewGuid()))).Number);
            Assert.Equal(51522,(await Assert.ThrowsAsync<SqlException>(()=>PublishBalanceRaw(Guid.NewGuid(),verification,detail))).Number);
        });
        Assert.Equal(detail,await _lease.QuerySingleAsync<string>("SELECT Evidence FROM binding.Assessment WHERE OperationId=@operation",new{operation}));
        // A corrected v3 result is a separate child, never a replacement of the old bytes.
        var child=Guid.NewGuid();
        Assert.False((await new SqlReconciliationBindingStore(_database).PublishCaptureDiagnosticAsync(child,verification,diagnostic,Ct,operation)).Eligible);
        var stored=await _lease.QuerySingleAsync<string>("SELECT Evidence FROM binding.Assessment WHERE OperationId=@operation",new{operation});
        Assert.Equal(detail,stored);
    }

    private Task<PublishedReconciliationBinding> PublishBalanceRaw(Guid operation,Guid verification,string detail,Guid? parent=null) =>
        _lease.QuerySingleAsync<PublishedReconciliationBinding>("binding.PublishCaptureDiagnostic",new{OperationId=operation,
            VerificationId=verification,Detail=detail,Digest=VerificationPublication.HashManifest(detail),ParentOperationId=parent},commandType:CommandType.StoredProcedure);

    private async Task AsBalanceRuntime(Func<Task> action)
    {
        await _lease.ExecuteAsync("CREATE USER Mission013BalanceProbe WITHOUT LOGIN; ALTER ROLE AvklareBindingRuntime ADD MEMBER Mission013BalanceProbe;");
        try
        {
            await _lease.ExecuteAsync("EXECUTE AS USER='Mission013BalanceProbe'");
            try { await action(); }
            finally { await _lease.ExecuteAsync("REVERT"); }
        }
        finally { await _lease.ExecuteAsync("DROP USER Mission013BalanceProbe"); }
    }
}
