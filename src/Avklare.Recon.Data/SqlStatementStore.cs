using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Dapper;
using static Avklare.Recon.Data.SqlCaptureStore;

namespace Avklare.Recon.Data;

public sealed class SqlStatementStore(ISqlConnectionFactory database)
{
    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public async Task<IssuedStatement> IssueAsync(StatementRequest request, CancellationToken cancellationToken = default)
    {
        StatementEligibility.Validate(request);
        var reconciliation = await new SqlCaptureStore(database).ReadReconciliationAsync(request.ReconciliationId, cancellationToken);
        StatementEligibility.ValidateEvidence(request, reconciliation);

        var account = request.Scope.AccountAsset.Account;
        var asset = request.Scope.AccountAsset.Asset;
        var rendering = request.Rendering;
        var metadata = new Metadata(request.Period.StartEvidence.Value, request.Period.EndEvidence.Value,
            rendering.AccountName, rendering.AccountCode, rendering.AssetCode, rendering.Version,
            rendering.DecimalPlaces, request.ReplacementReason);
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("statement.Issue", new
        {
            StatementId = request.OperationId, request.ReconciliationId, Classification = (byte)request.Classification,
            SourceKey = Key(account.Network.Source), NetworkKey = Key(account.Network.Network),
            AccountKey = Key(account.Value), CurrencyKey = Key(asset.Currency), IssuerKey = NullableIssuer(asset),
            request.Scope.Interval.First, request.Scope.Interval.Last,
            PeriodStart = request.Period.Start, PeriodEnd = request.Period.End,
            Metadata = JsonSerializer.Serialize(metadata), request.PredecessorId
        }, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        return await ReadAsync(request.OperationId, cancellationToken);
    }

    public async Task<bool> IsActiveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM statement.Snapshot WHERE StatementId = @Id)
                AND NOT EXISTS (SELECT 1 FROM statement.Snapshot WHERE PredecessorId = @Id) THEN 1 ELSE 0 END)
            """, new { Id = id }, cancellationToken: cancellationToken));
    }

    public async Task<IssuedStatement> ReadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<SnapshotRow>(new CommandDefinition("""
            SELECT Number, IssuedAt, ReconciliationId, RunId, Classification, ClassificationReason,
                FirstSequence, LastSequence, PeriodStart, PeriodEnd, Metadata, FinancialFacts, PredecessorId
            FROM statement.Snapshot WHERE StatementId = @Id
            """, new { Id = id }, cancellationToken: cancellationToken));

        var metadata = JsonSerializer.Deserialize<Metadata>(row.Metadata, MetadataOptions)
            ?? throw new JsonException("Statement metadata must be an object.");
        var facts = JsonSerializer.Deserialize<Facts>(row.FinancialFacts)!;
        var network = new SourceNetworkId(Text(facts.SourceKey), Text(facts.NetworkKey));
        var account = new AccountId(network, Text(facts.AccountKey));
        var asset = facts.IssuerKey.Length == 0
            ? AssetId.Native(network, Text(facts.CurrencyKey))
            : AssetId.Issued(network, Text(facts.CurrencyKey), Text(facts.IssuerKey));
        var accountAsset = new AccountAsset(account, asset);
        var scope = new ReconciliationScope(accountAsset, new SequenceInterval(row.FirstSequence, row.LastSequence));
        var request = new StatementRequest(id, row.ReconciliationId, scope, (StatementClassification)row.Classification,
            new StatementPeriod(row.PeriodStart, row.PeriodEnd, new EvidenceId(network, metadata.StartEvidence),
                new EvidenceId(network, metadata.EndEvidence)),
            new StatementRendering(metadata.AccountName, metadata.AccountCode, metadata.AssetCode, metadata.Version, metadata.DecimalPlaces),
            row.PredecessorId, metadata.ReplacementReason);
        StatementEligibility.Validate(request);
        var coverage = new CoverageAssessment(scope, (CoverageStatus)facts.CoverageStatus, (CoverageReason)facts.CoverageReasons);
        var balance = new BalanceAssessment(scope, (BalanceStatus)facts.BalanceStatus, (BalanceReason)facts.BalanceReasons,
            new BalanceObservation(accountAsset, facts.OpeningSequence, DecodeQuantity(facts.OpeningQuantity), Evidence(facts.OpeningKey)),
            new BalanceObservation(accountAsset, facts.ClosingSequence, DecodeQuantity(facts.ClosingQuantity), Evidence(facts.ClosingKey)),
            DecodeQuantity(facts.MovementTotal), DecodeQuantity(facts.CalculatedClosing), DecodeQuantity(facts.Difference));
        // SQL Server omits the nested JSON property when there are no movement rows.
        var entries = (facts.Entries ?? []).Select(entry => new StatementEntry(entry.RecordId, entry.Sequence,
            new Movement(new MovementId(Evidence(entry.RecordKey), accountAsset, Text(entry.ComponentKey)),
                DecodeQuantity(entry.Quantity))));
        return new IssuedStatement(request, row.Number, row.IssuedAt, row.RunId, row.ClassificationReason, coverage, balance,
            new EvidenceId(network, TranscriptReference(row.RunId)),
            facts.IndependentReference is null ? null : Evidence(facts.IndependentReference), facts.OpeningId, facts.ClosingId, [.. entries])
        {
            BindingAssessmentId = facts.BindingAssessmentId
        };

        EvidenceId Evidence(byte[] key) => new(network, Text(key));
    }

    private sealed record Metadata(
        [property: JsonRequired] string StartEvidence,
        [property: JsonRequired] string EndEvidence,
        [property: JsonRequired] string AccountName,
        [property: JsonRequired] string AccountCode,
        [property: JsonRequired] string AssetCode,
        [property: JsonRequired] int Version,
        [property: JsonRequired] int DecimalPlaces,
        string? ReplacementReason);
    private sealed record SnapshotRow(long Number, DateTimeOffset IssuedAt, Guid ReconciliationId, Guid RunId,
        byte Classification, string ClassificationReason, long FirstSequence, long LastSequence, DateTimeOffset PeriodStart,
        DateTimeOffset PeriodEnd, string Metadata, string FinancialFacts, Guid? PredecessorId);
    private sealed record Facts(byte[] SourceKey, byte[] NetworkKey, byte[] AccountKey, byte[] CurrencyKey, byte[] IssuerKey,
        byte[]? IndependentReference, byte CoverageStatus, int CoverageReasons, byte BalanceStatus, int BalanceReasons,
        string MovementTotal, string CalculatedClosing, string Difference, Guid OpeningId, Guid ClosingId,
        byte[] OpeningKey, byte[] ClosingKey, long OpeningSequence, long ClosingSequence,
        string OpeningQuantity, string ClosingQuantity, EntryRow[]? Entries, Guid? BindingAssessmentId);
    private sealed record EntryRow(long RecordId, long Sequence, byte[] RecordKey, byte[] ComponentKey, string Quantity);
}
