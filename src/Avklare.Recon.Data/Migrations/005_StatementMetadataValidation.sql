-- Match the application text contract using decoded UTF-16 code units.
CREATE FUNCTION statement.IsMetadataText(@value nvarchar(max))
RETURNS bit
AS
BEGIN
    IF @value IS NULL OR DATALENGTH(@value) NOT BETWEEN 2 AND 512 RETURN 0;
    DECLARE @index int = 1, @length int = DATALENGTH(@value) / 2, @unit int, @low int, @hasText bit = 0;
    WHILE @index <= @length
    BEGIN
        SET @unit = UNICODE(SUBSTRING(@value COLLATE Latin1_General_100_BIN2, @index, 1));
        IF @unit BETWEEN 55296 AND 56319
        BEGIN
            IF @index = @length RETURN 0;
            SET @index += 1;
            SET @low = UNICODE(SUBSTRING(@value COLLATE Latin1_General_100_BIN2, @index, 1));
            IF @low NOT BETWEEN 56320 AND 57343 RETURN 0;
        END
        ELSE IF @unit BETWEEN 56320 AND 57343 RETURN 0;
        IF @unit NOT BETWEEN 9 AND 13 AND @unit NOT BETWEEN 8192 AND 8202
            AND @unit NOT IN (32, 133, 160, 5760, 8232, 8233, 8239, 8287, 12288)
            SET @hasText = 1;
        SET @index += 1;
    END;
    RETURN @hasText;
END;
GO
ALTER PROCEDURE statement.Issue
    @StatementId uniqueidentifier, @ReconciliationId uniqueidentifier, @Classification tinyint,
    @SourceKey varbinary(257), @NetworkKey varbinary(257), @AccountKey varbinary(257),
    @CurrencyKey varbinary(257), @IssuerKey varbinary(257), @First bigint, @Last bigint,
    @PeriodStart datetimeoffset(7), @PeriodEnd datetimeoffset(7), @Metadata nvarchar(max),
    @PredecessorId uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @lock int;
        EXEC @lock = sys.sp_getapplock @Resource = 'AvklareStatementIssuance', @LockMode = 'Exclusive',
            @LockOwner = 'Transaction', @LockTimeout = 15000;
        IF @lock < 0 THROW 51201, 'Could not acquire statement issuance lock.', 1;

        DECLARE @network int = (SELECT NetworkId FROM capture.Network WHERE SourceKey = @SourceKey AND NetworkKey = @NetworkKey);
        IF @network IS NULL OR @AccountKey IS NULL OR @CurrencyKey IS NULL OR @IssuerKey IS NULL
            OR @StatementId IS NULL OR @StatementId = '00000000-0000-0000-0000-000000000000'
            OR @ReconciliationId IS NULL OR @Classification IS NULL OR @Classification NOT IN (1,2)
            OR @First IS NULL OR @Last IS NULL OR @First < 1 OR @Last < @First
            OR @PeriodStart IS NULL OR @PeriodEnd IS NULL OR @PeriodStart >= @PeriodEnd
            OR DATEPART(TZOFFSET, @PeriodStart) <> 0 OR DATEPART(TZOFFSET, @PeriodEnd) <> 0
            OR @Metadata IS NULL OR ISJSON(@Metadata) <> 1 OR DATALENGTH(@Metadata) > 20000
            THROW 51202, 'Invalid statement request.', 1;

        DECLARE @properties TABLE (Name nvarchar(32) PRIMARY KEY, JsonType int NOT NULL);
        INSERT @properties VALUES
            (N'StartEvidence', 1), (N'EndEvidence', 1), (N'AccountName', 1), (N'AccountCode', 1),
            (N'AssetCode', 1), (N'Version', 2), (N'DecimalPlaces', 2), (N'ReplacementReason', 1);
        DECLARE @metadataValues TABLE (Name nvarchar(32) NULL, Value nvarchar(max) NULL, JsonType int NOT NULL);
        INSERT @metadataValues
        SELECT p.Name, j.value, j.type
        FROM OPENJSON(@Metadata) j
        LEFT JOIN @properties p ON CONVERT(varbinary(8000), j.[key]) = CONVERT(varbinary(8000), p.Name);

        IF EXISTS (SELECT 1 FROM @metadataValues WHERE Name IS NULL)
            OR EXISTS (SELECT 1 FROM @metadataValues GROUP BY Name HAVING COUNT(*) > 1)
            OR EXISTS
            (
                SELECT 1 FROM @properties p LEFT JOIN @metadataValues v ON v.Name = p.Name
                WHERE p.Name <> N'ReplacementReason' AND (v.JsonType IS NULL OR v.JsonType <> p.JsonType)
            )
            OR EXISTS (SELECT 1 FROM @metadataValues WHERE JsonType = 1 AND statement.IsMetadataText(Value) <> 1)
            OR (@PredecessorId IS NULL AND EXISTS
                (SELECT 1 FROM @metadataValues WHERE Name = N'ReplacementReason' AND JsonType <> 0))
            OR (@PredecessorId IS NOT NULL AND
                (@PredecessorId = @StatementId OR NOT EXISTS
                    (SELECT 1 FROM @metadataValues WHERE Name = N'ReplacementReason' AND JsonType = 1)))
            THROW 51202, 'Invalid statement metadata.', 1;

        DECLARE @version nvarchar(max) = (SELECT Value FROM @metadataValues WHERE Name = N'Version'),
            @places nvarchar(max) = (SELECT Value FROM @metadataValues WHERE Name = N'DecimalPlaces');
        DECLARE @decimalPlaces int = TRY_CONVERT(int, @places);
        IF CONVERT(varbinary(max), @version) <> 0x3100
            OR @decimalPlaces IS NULL OR @decimalPlaces NOT BETWEEN 0 AND 128
            OR CONVERT(varbinary(max), @places) <> CONVERT(varbinary(max), CONVERT(nvarchar(3), @decimalPlaces))
            THROW 51202, 'Unsupported statement rendering inputs.', 1;


        IF EXISTS (SELECT 1 FROM statement.Snapshot WHERE StatementId = @StatementId)
        BEGIN
            IF NOT EXISTS
            (
                SELECT 1 FROM statement.Snapshot WHERE StatementId = @StatementId
                    AND ReconciliationId = @ReconciliationId AND Classification = @Classification
                    AND NetworkId = @network AND AccountKey = @AccountKey AND CurrencyKey = @CurrencyKey AND IssuerKey = @IssuerKey
                    AND FirstSequence = @First AND LastSequence = @Last AND PeriodStart = @PeriodStart AND PeriodEnd = @PeriodEnd
                    AND (PredecessorId = @PredecessorId OR (PredecessorId IS NULL AND @PredecessorId IS NULL))
                    AND DATALENGTH(Metadata) = DATALENGTH(@Metadata)
                    AND CONVERT(varbinary(max), Metadata) = CONVERT(varbinary(max), @Metadata)
            )
                THROW 51203, 'Statement operation was already used with a different request.', 1;
            COMMIT;
            RETURN;
        END;

        DECLARE @run uniqueidentifier, @independent varbinary(257), @coverage tinyint, @coverageReasons int;
        SELECT @run = c.RunId, @independent = c.IndependentReference,
            @coverage = r.CoverageStatus, @coverageReasons = r.CoverageReasons
        FROM capture.Reconciliation r JOIN capture.Run c ON c.RunId = r.RunId
        JOIN capture.BalanceObservation o ON o.ObservationId = r.OpeningId AND o.RunId = c.RunId
        JOIN capture.BalanceObservation z ON z.ObservationId = r.ClosingId AND z.RunId = c.RunId
        WHERE r.ReconciliationId = @ReconciliationId AND c.State = 1
            AND c.NetworkId = @network AND c.AccountKey = @AccountKey AND c.CurrencyKey = @CurrencyKey AND c.IssuerKey = @IssuerKey
            AND c.FirstSequence = @First AND c.LastSequence = @Last
            AND r.BalanceStatus = 1 AND r.BalanceReasons = 0 AND r.Difference = '0' AND r.CalculatedClosing COLLATE Latin1_General_100_BIN2 = z.Quantity
            AND o.SourceKey = @SourceKey AND z.SourceKey = @SourceKey AND o.NetworkKey = @NetworkKey AND z.NetworkKey = @NetworkKey
            AND o.AccountKey = @AccountKey AND z.AccountKey = @AccountKey AND o.CurrencyKey = @CurrencyKey AND z.CurrencyKey = @CurrencyKey
            AND o.IssuerKey = @IssuerKey AND z.IssuerKey = @IssuerKey AND o.Sequence = @First - 1 AND z.Sequence = @Last;
        IF @run IS NULL OR EXISTS (SELECT 1 FROM capture.Gap WHERE RunId = @run)
            OR NOT EXISTS (SELECT 1 FROM capture.Page WHERE RunId = @run AND NextMarker IS NULL)
            OR EXISTS (SELECT 1 FROM capture.Page WHERE RunId = @run AND (FirstSequence <> @First OR LastSequence <> @Last))
            THROW 51204, 'Reconciliation has invalid capture, scope or balance evidence.', 1;

        IF EXISTS
        (
            SELECT RecordKey FROM capture.PageRecord WHERE RunId = @run
            EXCEPT
            SELECT r.RecordKey FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId WHERE m.RunId = @run
        ) OR EXISTS
        (
            SELECT r.RecordKey FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId WHERE m.RunId = @run
            EXCEPT
            SELECT RecordKey FROM capture.PageRecord WHERE RunId = @run
        ) OR EXISTS
        (
            SELECT 1 FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId
            WHERE m.RunId = @run AND r.Sequence NOT BETWEEN @First AND @Last
        )
            THROW 51204, 'Capture membership differs from the bounded transcript.', 1;

        IF @Classification = 2 AND
        (
            @SourceKey <> CONVERT(varbinary(256), N'offline-fixture') + 0x01
            OR NOT EXISTS (SELECT 1 FROM statement.OfflineDemoNetwork WHERE NetworkId = @network)
        )
            THROW 51205, 'Demonstration requires an authorized offline fixture network.', 1;

        DECLARE @classificationReason varchar(50);
        IF @coverage = 2 AND @coverageReasons = 0 AND @independent IS NOT NULL
            AND NOT EXISTS
            (
                SELECT RecordKey FROM capture.Expected WHERE RunId = @run
                EXCEPT
                SELECT RecordKey FROM capture.PageRecord WHERE RunId = @run
            )
            AND NOT EXISTS
            (
                SELECT RecordKey FROM capture.PageRecord WHERE RunId = @run
                EXCEPT
                SELECT RecordKey FROM capture.Expected WHERE RunId = @run
            )
            SET @classificationReason = 'IndependentHistoryAndBalanceAgreement';
        ELSE IF @Classification = 2 AND @coverage = 0 AND @coverageReasons = 32 AND @independent IS NULL
            SET @classificationReason = 'IndependentRecordSetAbsent';
        ELSE
            THROW 51204, 'History evidence is insufficient for the requested classification.', 1;

        IF @PredecessorId IS NOT NULL AND NOT EXISTS
        (
            SELECT 1 FROM statement.Snapshot p WHERE p.StatementId = @PredecessorId
                AND p.NetworkId = @network AND p.AccountKey = @AccountKey AND p.CurrencyKey = @CurrencyKey AND p.IssuerKey = @IssuerKey
                AND p.Classification = @Classification AND p.FirstSequence = @First AND p.LastSequence = @Last
                AND p.PeriodStart = @PeriodStart AND p.PeriodEnd = @PeriodEnd
                AND NOT EXISTS (SELECT 1 FROM statement.Snapshot s WHERE s.PredecessorId = p.StatementId)
        )
            THROW 51206, 'Replacement requires the active predecessor with the same classification, scope and period.', 1;

        IF EXISTS
        (
            SELECT 1 FROM statement.Snapshot p WHERE p.NetworkId = @network AND p.AccountKey = @AccountKey
                AND p.CurrencyKey = @CurrencyKey AND p.IssuerKey = @IssuerKey AND p.Classification = @Classification
                AND (@PredecessorId IS NULL OR p.StatementId <> @PredecessorId)
                AND ((p.FirstSequence <= @Last AND p.LastSequence >= @First)
                    OR (p.PeriodStart < @PeriodEnd AND p.PeriodEnd > @PeriodStart))
                AND NOT EXISTS (SELECT 1 FROM statement.Snapshot s WHERE s.PredecessorId = p.StatementId)
        )
            THROW 51207, 'An active statement overlaps the requested scope and period.', 1;

        DECLARE @facts nvarchar(max) =
        (
            SELECT @SourceKey AS SourceKey, @NetworkKey AS NetworkKey, @AccountKey AS AccountKey,
                @CurrencyKey AS CurrencyKey, @IssuerKey AS IssuerKey, @independent AS IndependentReference,
                r.CoverageStatus, r.CoverageReasons, r.BalanceStatus, r.BalanceReasons, r.MovementTotal, r.CalculatedClosing,
                r.Difference, r.OpeningId, r.ClosingId, o.EvidenceKey AS OpeningKey, z.EvidenceKey AS ClosingKey,
                o.Sequence AS OpeningSequence, z.Sequence AS ClosingSequence, o.Quantity AS OpeningQuantity, z.Quantity AS ClosingQuantity,
                JSON_QUERY((
                    SELECT m.RecordId, r.Sequence, r.RecordKey, v.ComponentKey, v.Quantity
                    FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId
                    JOIN capture.Movement v ON v.RecordId = m.RecordId
                    WHERE m.RunId = @run AND v.AccountKey = @AccountKey AND v.CurrencyKey = @CurrencyKey AND v.IssuerKey = @IssuerKey
                    ORDER BY r.Sequence, r.RecordKey, v.ComponentKey
                    FOR JSON PATH
                )) AS Entries
            FROM capture.Reconciliation r JOIN capture.BalanceObservation o ON o.ObservationId = r.OpeningId
            JOIN capture.BalanceObservation z ON z.ObservationId = r.ClosingId
            WHERE r.ReconciliationId = @ReconciliationId
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );
        INSERT statement.Snapshot(StatementId, ReconciliationId, RunId, NetworkId, AccountKey, CurrencyKey, IssuerKey,
            Classification, ClassificationReason, FirstSequence, LastSequence, PeriodStart, PeriodEnd, Metadata, FinancialFacts, PredecessorId)
        VALUES (@StatementId, @ReconciliationId, @run, @network, @AccountKey, @CurrencyKey, @IssuerKey,
            @Classification, @classificationReason, @First, @Last, @PeriodStart, @PeriodEnd, @Metadata, @facts, @PredecessorId);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
