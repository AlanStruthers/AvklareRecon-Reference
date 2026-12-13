using System.Data;
using System.Runtime.InteropServices;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Dapper;

namespace Avklare.Recon.Data;

public sealed class SqlCaptureStore(ISqlConnectionFactory database) : IDurableCaptureStore
{
    public async Task<Guid> StartAsync(ReconciliationScope scope, IndependentManifest? manifest, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        var account = scope.AccountAsset.Account;
        var asset = scope.AccountAsset.Asset;
        if (manifest is not null && (manifest.Reference.Network != account.Network ||
            manifest.Reference.Value == TranscriptReference(runId)))
            throw new ArgumentException("Expected separate manifest evidence for the run network.", nameof(manifest));

        await ExecuteAsync("StartRun", new
        {
            RunId = runId, SourceKey = Key(account.Network.Source), NetworkKey = Key(account.Network.Network),
            AccountKey = Key(account.Value), CurrencyKey = Key(asset.Currency), IssuerKey = NullableIssuer(asset),
            First = scope.Interval.First, Last = scope.Interval.Last, IndependentReference = OptionalKey(manifest?.Reference),
            Expected = RecordKeys(manifest?.Records ?? [], account.Network)
        }, cancellationToken);
        return runId;
    }

    public async Task AppendPageAsync(Guid run, int page, CapturePage evidence, CancellationToken cancellationToken)
    {
        using var gaps = new DataTable();
        gaps.Columns.Add("FirstSequence", typeof(long));
        gaps.Columns.Add("LastSequence", typeof(long));
        foreach (var gap in evidence.KnownGaps.Distinct())
            gaps.Rows.Add(gap.First, gap.Last);

        await ExecuteAsync("AppendPage", new
        {
            RunId = run, PageNumber = page, RawPayload = Bytes(evidence.RawPayload),
            RequestMarker = OptionalBytes(evidence.RequestMarker), NextMarker = OptionalBytes(evidence.NextMarker),
            First = evidence.ReturnedInterval.First, Last = evidence.ReturnedInterval.Last,
            Records = RecordKeys(evidence.RecordIds),
            Gaps = gaps.AsTableValuedParameter("capture.Intervals")
        }, cancellationToken);
    }


    public async Task PostAsync(Guid run, RecordPosting posting, CancellationToken cancellationToken)
    {
        using var movements = new DataTable();
        foreach (var column in new[] { "AccountKey", "CurrencyKey", "IssuerKey", "ComponentKey" })
            movements.Columns.Add(column, typeof(byte[]));
        movements.Columns.Add("Quantity", typeof(string));

        foreach (var movement in posting.Movements)
        {
            if (movement.Id.Evidence != posting.Record.Id)
                throw new ArgumentException("Every movement must reference the posted record.", nameof(posting));
            var accountAsset = movement.Id.AccountAsset;
            movements.Rows.Add(Key(accountAsset.Account.Value), Key(accountAsset.Asset.Currency),
                NullableIssuer(accountAsset.Asset), Key(movement.Id.Component), EncodeQuantity(movement.Quantity));
        }

        var id = posting.Record.Id;
        await ExecuteAsync("PostRecord", new
        {
            RunId = run, RecordKey = Key(id.Value), posting.Record.Sequence, RawPayload = Bytes(posting.RawPayload),
            SourceKey = Key(id.Network.Source), NetworkKey = Key(id.Network.Network),
            Movements = movements.AsTableValuedParameter("capture.Movements")
        }, cancellationToken);
    }

    public Task FinalizeAsync(Guid run, CancellationToken cancellationToken) =>
        ExecuteAsync("FinalizeRun", new { RunId = run }, cancellationToken);

    public Task FailAsync(Guid run, string diagnostic, CancellationToken cancellationToken) =>
        ExecuteAsync("FailRun", new { RunId = run, Diagnostic = diagnostic }, cancellationToken);

    public async Task<CapturedHistory> ReadHistoryAsync(Guid run, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        // Check the seal in its own statement before requesting any membership or evidence.
        var header = await connection.QuerySingleAsync<RunRow>(new CommandDefinition("""
            SELECT n.SourceKey, n.NetworkKey, r.AccountKey, r.CurrencyKey, r.IssuerKey,
                   r.FirstSequence, r.LastSequence, r.IndependentReference, r.State
            FROM capture.Run r JOIN capture.Network n ON n.NetworkId = r.NetworkId
            WHERE r.RunId = @Run AND r.State IN (1,2)
            """, new { Run = run }, cancellationToken: cancellationToken));
        var network = new SourceNetworkId(Text(header.SourceKey), Text(header.NetworkKey));
        var asset = header.IssuerKey.Length == 0
            ? AssetId.Native(network, Text(header.CurrencyKey))
            : AssetId.Issued(network, Text(header.CurrencyKey), Text(header.IssuerKey));
        var accountAsset = new AccountAsset(new AccountId(network, Text(header.AccountKey)), asset);
        var scope = new ReconciliationScope(accountAsset, new SequenceInterval(header.FirstSequence, header.LastSequence));

        using var rows = await connection.QueryMultipleAsync(new CommandDefinition("""
            SELECT r.RecordKey, r.Sequence FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId
                WHERE m.RunId = @Run ORDER BY r.Sequence, r.RecordKey;
            SELECT r.RecordKey, v.ComponentKey, v.Quantity FROM capture.Member m
                JOIN capture.Record r ON r.RecordId = m.RecordId JOIN capture.Movement v ON v.RecordId = m.RecordId
                WHERE m.RunId = @Run AND v.AccountKey = @AccountKey AND v.CurrencyKey = @CurrencyKey AND v.IssuerKey = @IssuerKey
                ORDER BY r.Sequence, r.RecordKey, v.ComponentKey;
            SELECT FirstSequence, LastSequence, RequestMarker, NextMarker FROM capture.Page WHERE RunId = @Run ORDER BY PageNumber;
            SELECT DISTINCT FirstSequence, LastSequence FROM capture.Gap WHERE RunId = @Run;
            SELECT RecordKey FROM capture.Expected WHERE RunId = @Run;
            """, new { Run = run, header.AccountKey, header.CurrencyKey, header.IssuerKey }, cancellationToken: cancellationToken));
        var records = (await rows.ReadAsync<RecordRow>()).Select(row => new SourceRecord(Evidence(row.RecordKey), row.Sequence)).ToArray();
        var movements = (await rows.ReadAsync<MovementRow>()).Select(row =>
            new Movement(new MovementId(Evidence(row.RecordKey), accountAsset, Text(row.ComponentKey)), DecodeQuantity(row.Quantity)));
        var pages = (await rows.ReadAsync<PageRow>()).ToArray();
        var gaps = (await rows.ReadAsync<IntervalRow>()).Select(row => new SequenceInterval(row.FirstSequence, row.LastSequence));
        var expected = (await rows.ReadAsync<byte[]>()).Select(Evidence).ToHashSet();
        var basis = header.IndependentReference is not null && network.Source is "offline-fixture" or "fixture"
            ? new RecordSetVerificationBasis(scope, Evidence(header.IndependentReference)) : null;
        var verification = basis is null ? VerificationStatus.Unknown :
            expected.SetEquals(records.Select(record => record.Id)) ? VerificationStatus.Verified : VerificationStatus.Failed;
        var exhausted = pages.Length > 0 && pages[^1].NextMarker is null;
        var markers = new HashSet<string>(StringComparer.Ordinal);
        byte[]? previous = null;
        for (var index = 0; index < pages.Length; index++)
        {
            var page = pages[index];
            exhausted &= (previous is null) == (page.RequestMarker is null) &&
                previous.AsSpan().SequenceEqual(page.RequestMarker) &&
                (page.NextMarker is not null ? markers.Add(Convert.ToBase64String(page.NextMarker)) : index == pages.Length - 1);
            previous = page.NextMarker;
        }
        var first = pages.Length == 0 ? 0 : pages.Max(page => page.FirstSequence);
        var last = pages.Length == 0 ? 0 : pages.Min(page => page.LastSequence);
        var coverage = new CoverageEvidence(scope, new EvidenceId(network, TranscriptReference(run)),
            first > 0 && last >= first ? new SequenceInterval(first, last) : null, exhausted, verification,
            header.State == 1 ? VerificationStatus.Verified : VerificationStatus.Failed, gaps, basis);
        return new CapturedHistory(scope, records, movements, coverage);

        EvidenceId Evidence(byte[] key) => new(network, Text(key));
    }

    public async Task SaveReconciliationAsync(Guid id, Guid run, ReconciliationResult result,
        string? openingPayload, string? closingPayload, CancellationToken cancellationToken)
    {
        var balance = result.Balance;
        using var observations = new DataTable();
        observations.Columns.Add("IsClosing", typeof(bool));
        foreach (var column in new[] { "SourceKey", "NetworkKey", "AccountKey", "CurrencyKey", "IssuerKey" })
            observations.Columns.Add(column, typeof(byte[]));
        observations.Columns.Add("Sequence", typeof(long));
        observations.Columns.Add("EvidenceKey", typeof(byte[]));
        observations.Columns.Add("Quantity", typeof(string));
        AddObservation(false, balance.Opening);
        AddObservation(true, balance.ObservedClosing);

        await ExecuteAsync("SaveReconciliation", new
        {
            Id = id, RunId = run, CoverageStatus = (byte)result.Coverage.Status, CoverageReasons = (int)result.Coverage.Reasons,
            BalanceStatus = (byte)balance.Status, BalanceReasons = (int)balance.Reasons,
            Observations = observations.AsTableValuedParameter("capture.BalanceObservations"),
            OpeningPayload = OptionalBytes(openingPayload), ClosingPayload = OptionalBytes(closingPayload),
            MovementTotal = EncodeQuantity(balance.CapturedMovementTotal), CalculatedClosing = EncodeOptional(balance.CalculatedClosing),
            Difference = EncodeOptional(balance.Difference)
        }, cancellationToken);

        void AddObservation(bool isClosing, BalanceObservation? observation)
        {
            if (observation is null)
                return;
            var account = observation.AccountAsset.Account;
            var asset = observation.AccountAsset.Asset;
            observations.Rows.Add(isClosing, Key(account.Network.Source), Key(account.Network.Network), Key(account.Value),
                Key(asset.Currency), NullableIssuer(asset), observation.Sequence, Key(observation.Evidence.Value),
                EncodeQuantity(observation.Quantity));
        }
    }

    public async Task<ReconciliationResult> ReadReconciliationAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        using var rows = await connection.QueryMultipleAsync(new CommandDefinition("""
            SELECT RunId, CoverageStatus, CoverageReasons, BalanceStatus, BalanceReasons,
                MovementTotal, CalculatedClosing, Difference
            FROM capture.Reconciliation WHERE ReconciliationId = @Id;
            SELECT o.SourceKey, o.NetworkKey, o.AccountKey, o.CurrencyKey, o.IssuerKey, o.Sequence, o.EvidenceKey, o.Quantity
            FROM capture.Reconciliation r JOIN capture.BalanceObservation o ON o.ObservationId = r.OpeningId
            WHERE r.ReconciliationId = @Id;
            SELECT o.SourceKey, o.NetworkKey, o.AccountKey, o.CurrencyKey, o.IssuerKey, o.Sequence, o.EvidenceKey, o.Quantity
            FROM capture.Reconciliation r JOIN capture.BalanceObservation o ON o.ObservationId = r.ClosingId
            WHERE r.ReconciliationId = @Id;
            """, new { Id = id }, cancellationToken: cancellationToken));
        var row = await rows.ReadSingleAsync<ResultRow>();
        var opening = ReadObservation(await rows.ReadSingleOrDefaultAsync<ObservationRow>());
        var closing = ReadObservation(await rows.ReadSingleOrDefaultAsync<ObservationRow>());
        var history = await ReadHistoryAsync(row.RunId, cancellationToken);
        var scope = history.Scope;
        return new(history, new(scope, (CoverageStatus)row.CoverageStatus, (CoverageReason)row.CoverageReasons),
            new(scope, (BalanceStatus)row.BalanceStatus, (BalanceReason)row.BalanceReasons,
                opening, closing,
                DecodeQuantity(row.MovementTotal), DecodeOptional(row.CalculatedClosing), DecodeOptional(row.Difference)));

        BalanceObservation? ReadObservation(ObservationRow? observation)
        {
            if (observation is null)
                return null;
            if (observation.SourceKey is null)
                throw new InvalidOperationException($"Reconciliation {id} contains a legacy observation without recorded identity.");
            var network = new SourceNetworkId(Text(observation.SourceKey), Text(observation.NetworkKey!));
            var asset = observation.IssuerKey!.Length == 0
                ? AssetId.Native(network, Text(observation.CurrencyKey!))
                : AssetId.Issued(network, Text(observation.CurrencyKey!), Text(observation.IssuerKey));
            var accountAsset = new AccountAsset(new AccountId(network, Text(observation.AccountKey!)), asset);
            return new(accountAsset, observation.Sequence, DecodeQuantity(observation.Quantity),
                new EvidenceId(network, Text(observation.EvidenceKey)));
        }
    }

    private async Task ExecuteAsync(string procedure, object parameters, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("capture." + procedure, parameters,
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    private static DataTable RecordKeyTable(IEnumerable<EvidenceId> ids, SourceNetworkId? network)
    {
        var table = new DataTable();
        table.Columns.Add("RecordKey", typeof(byte[]));
        foreach (var id in ids.Distinct())
        {
            if (network is not null && id.Network != network)
                throw new ArgumentException("Record IDs must match the capture network.", nameof(ids));
            table.Rows.Add(Key(id.Value));
        }
        return table;
    }

    private static SqlMapper.ICustomQueryParameter RecordKeys(IEnumerable<EvidenceId> ids, SourceNetworkId? network = null) =>
        RecordKeyTable(ids, network).AsTableValuedParameter("capture.RecordKeys");

    internal static string TranscriptReference(Guid run) => $"capture-run:{run:D}";

    internal static byte[] Key(string value)
    {
        if (value.Length is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(value), "Identity must contain 1 to 128 UTF-16 code units.");
        var key = new byte[value.Length * 2 + 1];
        Bytes(value).CopyTo(key, 0);
        key[^1] = 1;
        return key;
    }

    private static byte[] Bytes(string value) => MemoryMarshal.AsBytes(value.AsSpan()).ToArray();
    private static byte[]? OptionalBytes(string? value) => value is null ? null : Bytes(value);
    internal static string Text(byte[] key) => new(MemoryMarshal.Cast<byte, char>(key.AsSpan(0, key.Length - 1)));
    internal static byte[] NullableIssuer(AssetId asset) => asset.Issuer is null ? [] : Key(asset.Issuer);
    private static byte[]? OptionalKey(EvidenceId? id) => id is null ? null : Key(id.Value);

    private static string EncodeQuantity(ExactQuantity quantity)
    {
        var text = quantity.ToString();
        var whole = text.AsSpan().TrimStart('-');
        var point = whole.IndexOf('.');
        if ((point < 0 ? whole.Length : point) > 256)
            throw new OverflowException("SQL capture supports at most 256 integer digits.");
        return text;
    }

    internal static ExactQuantity DecodeQuantity(string text)
    {
        var quantity = ExactQuantity.Parse(text);
        if (EncodeQuantity(quantity) != text)
            throw new FormatException("Stored quantity is not canonical.");
        return quantity;
    }

    private static string? EncodeOptional(ExactQuantity? quantity) => quantity is null ? null : EncodeQuantity(quantity.Value);
    private static ExactQuantity? DecodeOptional(string? text) => text is null ? null : DecodeQuantity(text);

    private sealed record RunRow(byte[] SourceKey, byte[] NetworkKey, byte[] AccountKey, byte[] CurrencyKey,
        byte[] IssuerKey, long FirstSequence, long LastSequence, byte[]? IndependentReference, byte State);
    private sealed record RecordRow(byte[] RecordKey, long Sequence);
    private sealed record MovementRow(byte[] RecordKey, byte[] ComponentKey, string Quantity);
    private sealed record IntervalRow(long FirstSequence, long LastSequence);
    private sealed record PageRow(long FirstSequence, long LastSequence, byte[]? RequestMarker, byte[]? NextMarker);
    private sealed record ResultRow(Guid RunId, byte CoverageStatus, int CoverageReasons, byte BalanceStatus, int BalanceReasons,
        string MovementTotal, string? CalculatedClosing, string? Difference);
    private sealed record ObservationRow(byte[]? SourceKey, byte[]? NetworkKey, byte[]? AccountKey, byte[]? CurrencyKey,
        byte[]? IssuerKey, long Sequence, byte[] EvidenceKey, string Quantity);
}
