using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Xunit;

namespace Avklare.Recon.Sources.Xrpl.Tests;

public sealed class CaptureDiagnosticTests
{
    private const string Account = "rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa";
    private const string Endpoint = "https://s.altnet.rippletest.net:51234/";
    private static readonly string Network = "testnet-1-session-"+Guid.NewGuid().ToString("N");
    private static readonly BindingHeader[] Headers = [new(100,new('A',64),new('C',64),new('0',64)),new(101,new('B',64),new('A',64),new('D',64))];
    private static readonly BindingRecord[] Records = [new(new('E',64),101,new('B',64),0,new('F',64),new('1',64)),new(new('2',64),101,new('B',64),1,new('3',64),new('4',64))];
    private static readonly DiagnosticFinancialMovement[] Moves = [new(Records[0].Id,"XRP",null,"fee","-0.00001")];

    private static DiagnosticCaptureInput Input() => new(Guid.NewGuid(),Guid.NewGuid(),"xrpl",Network,Account,"XRP",null,101,101,1,
        null,null,null,null,[new(JsonSerializer.Serialize(new { networkId=1,session=Network,endpoint=Endpoint,
            headers=Headers.Select(h => JsonSerializer.Serialize(new { result=new { ledger_index=h.Ledger,ledger_hash=h.Hash,
                ledger=new { parent_hash=h.ParentHash,transaction_hash=h.TransactionRoot } } })) }))],
        Records.Select(r => new DiagnosticCapturedRecord(r.Id,r.Ledger,JsonSerializer.Serialize(new { ledger_hash=r.LedgerHash,meta=new { TransactionIndex=r.TransactionIndex } }))).ToArray(),
        [new(Records[0].Id,"fee","-0.00001")]);

    private static Task<CaptureDiagnostic> Assess(DiagnosticCaptureInput input,string[]? unresolved=null,
        DiagnosticFinancialMovement[]? movements=null,bool populateSnapshot=true)
    {
        if(populateSnapshot && input.ReconciliationBalance is null) input=input with { ReconciliationBalance=Snapshot(input) };
        return XrplCaptureDiagnostic.AssessAsync([input],Headers,Records,movements ?? Moves,
            Account,unresolved ?? [],"unknown","attested","decoder","model","lock",CancellationToken.None);
    }

    private static DiagnosticBalanceSnapshot Snapshot(DiagnosticCaptureInput input)
    {
        var network=new SourceNetworkId(input.Source,input.Network);
        var scope=new ReconciliationScope(new(new(network,input.Account),AssetId.Native(network,"XRP")),new(input.First,input.Last));
        var history=new CapturedHistory(scope,input.Records.Select(r=>new SourceRecord(new(network,r.Id),r.Ledger)),
            input.Movements.Select(m=>new Movement(new(new(network,m.RecordId),scope.AccountAsset,m.Component),ExactQuantity.Parse(m.Quantity))));
        BalanceObservation? Observation(DiagnosticObservation? value)=>value is null?null:new(scope.AccountAsset,value.Ledger,
            ExactQuantity.Parse(value.Quantity),new(network,value.EvidenceId));
        return DiagnosticBalanceSnapshot.From(Reconciliation.Calculate(history,Observation(input.Opening),Observation(input.Closing)).Balance);
    }

    [Fact]
    public async Task FinancialMatchDoesNotSupplyBalancesCompletenessOrTrust()
    {
        var result = await Assess(Input());
        Assert.Equal("Matched",result.FinancialBinding);
        Assert.Equal("unknown",result.HistoryCompleteness);
        Assert.Equal("attested",result.SourceTrust);
        Assert.Equal("Unqualified",result.BalanceCorroboration);
        Assert.Equal("Unknown",result.Assets.Single().Balance);
        Assert.Null(result.Assets.Single().CalculatedClosing);
    }

    [Theory]
    [InlineData("zero-record")]
    [InlineData("quantity")]
    [InlineData("component")]
    [InlineData("index")]
    [InlineData("offsetting")]
    public async Task ExactComparisonsDetectDifferencesDespiteUnchangedTotals(string mutation)
    {
        var input = Input();
        input = mutation switch
        {
            "zero-record" => input with { Records=[input.Records[0]] },
            "quantity" => input with { Movements=[input.Movements[0] with { Quantity="-0.000011" }] },
            "component" => input with { Movements=[input.Movements[0] with { Component="wrong" }] },
            "index" => input with { Records=[input.Records[0] with { Raw=JsonSerializer.Serialize(new { ledger_hash=new string('B',64),meta=new { TransactionIndex=9 } }) },input.Records[1]] },
            _ => input with { Movements=[input.Movements[0],new(Records[1].Id,"debit","-7"),new(Records[1].Id,"credit","7")] }
        };
        Assert.Equal("Mismatch",(await Assess(input)).FinancialBinding);
    }

    [Fact]
    public async Task UnresolvedEffectsAndOmittedAssetsCannotCompareSuccessfully()
    {
        var unknown = await Assess(Input(),["Unreviewed monetary semantics"]);
        Assert.Equal("Unknown",unknown.FinancialBinding);
        Assert.Equal("Unknown",unknown.Assets.Single().Membership);
        Assert.Equal("Unknown",unknown.Assets.Single().Movements);
        Assert.Equal("Mismatch",(await Assess(Input(),movements:[..Moves,new(Records[0].Id,"USD",Account,"asset","1")])).FinancialBinding);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("state")]
    [InlineData("network")]
    [InlineData("range")]
    [InlineData("headers")]
    public async Task RejectsMissingOrDifferentScopeAndAnchors(string mutation)
    {
        var input = Input();
        input = mutation switch
        {
            "account" => input with { Account="wrong" },
            "state" => input with { State=2 },
            "network" => input with { Network="testnet-1-session-"+Guid.NewGuid().ToString("N") },
            "range" => input with { First=100 },
            _ => input with { Pages=[new("{}")] }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Assess(input));
    }

    [Theory]
    [InlineData("agree")]
    [InlineData("disagree")]
    [InlineData("wrong-anchor")]
    [InlineData("missing")]
    [InlineData("missing-opening")]
    [InlineData("unavailable")]
    public async Task BalanceAssessmentIsIndependentAndRequiresRetainedAnchors(string mode)
    {
        var input=Input();
        var opening=await Balance(Headers[0],"1000000");
        var closing=await Balance(Headers[1],mode=="disagree" ? "1000000" : "999990");
        input=input with { Opening=opening.Item1,OpeningPayload=opening.Item2,Closing=closing.Item1,ClosingPayload=closing.Item2 };
        if(mode=="wrong-anchor") input=input with { ClosingPayload=input.ClosingPayload!.Replace(Headers[1].Hash,new string('9',64),StringComparison.Ordinal) };
        if(mode=="missing") input=input with { ClosingPayload=null };
        if(mode=="missing-opening") input=input with { OpeningPayload=null };
        if(mode=="unavailable") input=input with { OpeningPayload=null,ClosingPayload=null };
        var result=await Assess(input);
        Assert.Equal("Matched",result.FinancialBinding);
        var asset=result.Assets.Single();
        var full=mode is "agree" or "disagree";
        Assert.Equal(full ? mode=="agree" ? "Agree" : "Disagree" : "Unknown",asset.Balance);
        Assert.Equal(full ? "Full" : mode=="unavailable" ? "Unavailable" : "Partial",asset.BalanceEvidence);
        Assert.Equal(mode is not ("missing-opening" or "unavailable"),asset.OpeningUsable);
        Assert.Equal(full || mode=="missing-opening",asset.ClosingUsable);
        if(!full) Assert.Null(asset.Difference);
        if(!asset.OpeningUsable) Assert.Null(asset.CalculatedClosing);
        Assert.Equal("unknown",result.HistoryCompleteness);
        Assert.Equal("Unqualified",result.BalanceCorroboration);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("status")]
    [InlineData("reasons")]
    [InlineData("total")]
    [InlineData("closing")]
    [InlineData("difference")]
    public async Task RecomputesPersistedSummaryWithExactArithmeticBeforeEvidenceAssessment(string corruption)
    {
        var input=Input();
        var stored=Snapshot(input);
        input=input with { ReconciliationBalance=corruption switch
        {
            "missing"=>null,"status"=>stored with { Status="Agree" },"reasons"=>stored with { Reasons=0 },
            "total"=>stored with { MovementTotal="0" },"closing"=>stored with { CalculatedClosing="0" },
            _=>stored with { Difference="0" }
        }};
        await Assert.ThrowsAsync<InvalidDataException>(()=>Assess(input,populateSnapshot:false));
    }

    private static async Task<(DiagnosticObservation,string)> Balance(BindingHeader header,string drops)
    {
        var raw=JsonSerializer.Serialize(new { result=new { status="success",validated=true,ledger_index=header.Ledger,ledger_hash=header.Hash,
            account_data=new { Account,Balance=drops,OwnerCount=0 } } });
        var network=new SourceNetworkId("xrpl",Network);
        var scope=new AccountAsset(new AccountId(network,Account),AssetId.Native(network,"XRP"));
        var read=await new XrplBalanceSource(new FakeTransport(raw),new Dictionary<uint,string>{{(uint)header.Ledger,header.Hash}}).ReadAsync(scope,header.Ledger);
        return (new(Guid.NewGuid(),header.Ledger,read.Observation!.Quantity.ToString(),read.Observation.Evidence.Value),
            JsonSerializer.Serialize(new { endpoint=Endpoint,ledger=header.Ledger,ledgerHash=header.Hash,status=read.Status.ToString(),responses=new[]{raw} }));
    }
}
