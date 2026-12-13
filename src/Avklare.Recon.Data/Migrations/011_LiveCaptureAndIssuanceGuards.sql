ALTER PROCEDURE capture.StartRun
    @RunId uniqueidentifier, @SourceKey varbinary(257), @NetworkKey varbinary(257),
    @AccountKey varbinary(257), @CurrencyKey varbinary(257), @IssuerKey varbinary(257),
    @First bigint, @Last bigint, @IndependentReference varbinary(257), @Expected capture.RecordKeys READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @offline varbinary(257) = CONVERT(varbinary(256),N'offline-fixture') + 0x01,
        @fixture varbinary(257) = CONVERT(varbinary(256),N'fixture') + 0x01;
    IF @SourceKey IN (@offline,@fixture) AND USER_NAME() <> 'dbo' AND ISNULL(IS_ROLEMEMBER('db_owner'),0) <> 1
        THROW 51000, 'Offline fixture capture requires test administration.', 1;
    IF (@SourceKey IS NULL OR @SourceKey NOT IN (@offline,@fixture)) AND
        (@IndependentReference IS NOT NULL OR EXISTS(SELECT 1 FROM @Expected))
        THROW 51000, 'The generic capture path accepts independent manifests only for offline fixtures.', 1;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @network int;
        SELECT @network = NetworkId FROM capture.Network WITH (UPDLOCK, HOLDLOCK)
        WHERE SourceKey = @SourceKey AND NetworkKey = @NetworkKey;
        IF @network IS NULL
        BEGIN
            INSERT capture.Network(SourceKey, NetworkKey) VALUES (@SourceKey, @NetworkKey);
            SET @network = CONVERT(int, SCOPE_IDENTITY());
        END;
        IF @IndependentReference IS NULL AND EXISTS (SELECT 1 FROM @Expected)
            THROW 51000, 'Expected records require an independent reference.', 1;
        INSERT capture.Run(RunId, NetworkId, AccountKey, CurrencyKey, IssuerKey, FirstSequence, LastSequence, IndependentReference)
        VALUES (@RunId, @network, @AccountKey, @CurrencyKey, @IssuerKey, @First, @Last, @IndependentReference);
        INSERT capture.Expected SELECT @RunId, RecordKey FROM @Expected;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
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
    DECLARE @testPrefix varbinary(64) = CONVERT(varbinary(64), N'mission013-fixture-');
    IF SUBSTRING(@NetworkKey,1,DATALENGTH(@testPrefix)) = @testPrefix
        THROW 51206, 'Bound deterministic issuance requires its dedicated procedure.', 1;
    IF @Classification = 1 AND (@SourceKey IS NULL OR @SourceKey NOT IN
        (CONVERT(varbinary(256),N'offline-fixture') + 0x01, CONVERT(varbinary(256),N'fixture') + 0x01))
        THROW 51206, 'Verified live statement issuance is disabled.', 1;
    EXEC statement.IssueOfflineCore @StatementId,@ReconciliationId,@Classification,@SourceKey,@NetworkKey,
        @AccountKey,@CurrencyKey,@IssuerKey,@First,@Last,@PeriodStart,@PeriodEnd,@Metadata,@PredecessorId;
END;
GO
CREATE ROLE AvklareCaptureRuntime;
GO
GRANT SELECT ON SCHEMA::capture TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.StartRun TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.AppendPage TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.PostRecord TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.FinalizeRun TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.FailRun TO AvklareCaptureRuntime;
GRANT EXECUTE ON capture.SaveReconciliation TO AvklareCaptureRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.RecordKeys TO AvklareCaptureRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.Intervals TO AvklareCaptureRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.Movements TO AvklareCaptureRuntime;
GRANT EXECUTE, REFERENCES ON TYPE::capture.BalanceObservations TO AvklareCaptureRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::capture TO AvklareCaptureRuntime;
GO
ALTER PROCEDURE capture.FinalizeRun @RunId uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @network int, @account varbinary(257), @currency varbinary(257), @issuer varbinary(257),
            @first bigint, @last bigint, @reference varbinary(257), @state tinyint;
        SELECT @network = NetworkId, @account = AccountKey, @currency = CurrencyKey, @issuer = IssuerKey,
            @first = FirstSequence, @last = LastSequence, @reference = IndependentReference, @state = State
        FROM capture.Run WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId;
        IF @state = 1
        BEGIN
            COMMIT;
            RETURN;
        END;
        IF @state IS NULL OR @state <> 0 THROW 51001, 'Capture run is not open.', 1;

        DECLARE @lastPage int = (SELECT MAX(PageNumber) FROM capture.Page WHERE RunId = @RunId);
        IF @lastPage IS NULL OR EXISTS
        (
            SELECT 1 FROM capture.Page p
            LEFT JOIN capture.Page prior ON prior.RunId = p.RunId AND prior.PageNumber = p.PageNumber - 1
            WHERE p.RunId = @RunId AND
            (
                p.FirstSequence <> @first OR p.LastSequence <> @last
                OR (p.PageNumber = 1 AND p.RequestMarker IS NOT NULL)
                OR (p.PageNumber > 1 AND (p.RequestMarker IS NULL OR prior.NextMarker IS NULL
                    OR p.RequestMarker <> prior.NextMarker OR DATALENGTH(p.RequestMarker) <> DATALENGTH(prior.NextMarker)))
                OR (p.PageNumber = @lastPage AND p.NextMarker IS NOT NULL)
            )
        )
        OR EXISTS
        (
            SELECT 1 FROM capture.Page p JOIN capture.Page prior ON prior.RunId = p.RunId AND prior.PageNumber < p.PageNumber
            WHERE p.RunId = @RunId AND p.NextMarker = prior.NextMarker
                AND DATALENGTH(p.NextMarker) = DATALENGTH(prior.NextMarker)
        )
        OR EXISTS (SELECT 1 FROM capture.Gap WHERE RunId = @RunId)
            THROW 51007, 'Pages do not establish uninterrupted bounded exhaustion.', 1;

        IF EXISTS
        (
            SELECT RecordKey FROM capture.PageRecord WHERE RunId = @RunId
            EXCEPT
            SELECT r.RecordKey FROM capture.Member m JOIN capture.Record r ON r.RecordId = m.RecordId WHERE m.RunId = @RunId
        )
        OR EXISTS
        (
            SELECT 1 FROM capture.PageRecord pr JOIN capture.Page p ON p.RunId = pr.RunId AND p.PageNumber = pr.PageNumber
            JOIN capture.Record r ON r.NetworkId = @network AND r.RecordKey = pr.RecordKey
            WHERE pr.RunId = @RunId AND r.Sequence NOT BETWEEN p.FirstSequence AND p.LastSequence
        )
            THROW 51008, 'Page manifest is missing durably posted records or has inconsistent bounds.', 1;

        UPDATE capture.Run SET State = 1 WHERE RunId = @RunId;

        -- Only independently verified intervals can serve as progress evidence.
        IF @reference IS NOT NULL AND EXISTS
            (SELECT 1 FROM capture.Network WHERE NetworkId=@network
                AND SourceKey IN (CONVERT(varbinary(256),N'offline-fixture') + 0x01,
                    CONVERT(varbinary(256),N'fixture') + 0x01))
            AND NOT EXISTS
        (
            SELECT RecordKey FROM capture.Expected WHERE RunId = @RunId
            EXCEPT
            SELECT RecordKey FROM capture.PageRecord WHERE RunId = @RunId
        )
        AND NOT EXISTS
        (
            SELECT RecordKey FROM capture.PageRecord WHERE RunId = @RunId
            EXCEPT
            SELECT RecordKey FROM capture.Expected WHERE RunId = @RunId
        )
        BEGIN
            DECLARE @savedLast bigint;
            SELECT @savedLast = LastSequence FROM capture.CaptureCheckpoint WITH (UPDLOCK, HOLDLOCK)
            WHERE NetworkId = @network AND AccountKey = @account AND CurrencyKey = @currency
                AND IssuerKey = @issuer AND FirstSequence = @first;
            IF @savedLast IS NULL
                INSERT capture.CaptureCheckpoint VALUES (@network, @account, @currency, @issuer, @first, @last, @RunId);
            ELSE IF @savedLast < @last
                UPDATE capture.CaptureCheckpoint SET LastSequence = @last, RunId = @RunId
                WHERE NetworkId = @network AND AccountKey = @account AND CurrencyKey = @currency
                    AND IssuerKey = @issuer AND FirstSequence = @first;
        END;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE statement.IssueOfflineCore
    @StatementId uniqueidentifier, @ReconciliationId uniqueidentifier, @Classification tinyint,
    @SourceKey varbinary(257), @NetworkKey varbinary(257), @AccountKey varbinary(257),
    @CurrencyKey varbinary(257), @IssuerKey varbinary(257), @First bigint, @Last bigint,
    @PeriodStart datetimeoffset(7), @PeriodEnd datetimeoffset(7), @Metadata nvarchar(max),
    @PredecessorId uniqueidentifier, @BindingAssessmentId uniqueidentifier = NULL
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
            AND r.BalanceStatus = 1 AND r.BalanceReasons = 0 AND r.Difference = '0' AND r.CalculatedClosing COLLATE Latin1_General_100_BIN2 = z.Quantity COLLATE Latin1_General_100_BIN2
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
                @BindingAssessmentId AS BindingAssessmentId,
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
            @Classification, CASE WHEN @BindingAssessmentId IS NULL THEN @classificationReason ELSE 'DeterministicBoundFixture' END,
            @First, @Last, @PeriodStart, @PeriodEnd, @Metadata, @facts, @PredecessorId);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
ALTER PROCEDURE capture.SaveReconciliation
    @Id uniqueidentifier, @RunId uniqueidentifier,
    @CoverageStatus tinyint, @CoverageReasons int, @BalanceStatus tinyint, @BalanceReasons int,
    @Observations capture.BalanceObservations READONLY,
    @OpeningPayload varbinary(max), @ClosingPayload varbinary(max),
    @MovementTotal nvarchar(max), @CalculatedClosing nvarchar(max), @Difference nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        IF NOT EXISTS (SELECT 1 FROM capture.Run WHERE RunId = @RunId AND State IN (1,2))
            THROW 51009, 'Reconciliation requires sealed capture membership.', 1;
        IF @CoverageStatus=2 AND NOT EXISTS (
            SELECT 1 FROM capture.Run r JOIN capture.Network n ON n.NetworkId=r.NetworkId
            WHERE r.RunId=@RunId AND n.SourceKey IN (CONVERT(varbinary(256),N'offline-fixture') + 0x01,
                CONVERT(varbinary(256),N'fixture') + 0x01))
            THROW 51009, 'The generic reconciliation path cannot publish complete live coverage.', 1;
        IF capture.IsQuantity(@MovementTotal) <> 1
            OR (@CalculatedClosing IS NOT NULL AND capture.IsQuantity(@CalculatedClosing) <> 1)
            OR (@Difference IS NOT NULL AND capture.IsQuantity(@Difference) <> 1)
            OR EXISTS (SELECT 1 FROM @Observations WHERE capture.IsQuantity(Quantity) <> 1)
            THROW 51004, 'Invalid reconciliation quantities.', 1;

        DECLARE @openingId uniqueidentifier = NEWID(), @closingId uniqueidentifier = NEWID();
        INSERT capture.BalanceObservation(ObservationId, RunId, Sequence, EvidenceKey, Quantity,
            SourceKey, NetworkKey, AccountKey, CurrencyKey, IssuerKey)
        SELECT CASE WHEN IsClosing = 1 THEN @closingId ELSE @openingId END, @RunId, Sequence, EvidenceKey, Quantity,
            SourceKey, NetworkKey, AccountKey, CurrencyKey, IssuerKey
        FROM @Observations;

        INSERT capture.Reconciliation(ReconciliationId, RunId, CoverageStatus, CoverageReasons, BalanceStatus, BalanceReasons,
            OpeningId, ClosingId, OpeningEvidencePayload, ClosingEvidencePayload, MovementTotal, CalculatedClosing, Difference)
        VALUES (@Id, @RunId, @CoverageStatus, @CoverageReasons, @BalanceStatus, @BalanceReasons,
            CASE WHEN EXISTS (SELECT 1 FROM @Observations WHERE IsClosing = 0) THEN @openingId END,
            CASE WHEN EXISTS (SELECT 1 FROM @Observations WHERE IsClosing = 1) THEN @closingId END,
            @OpeningPayload, @ClosingPayload, @MovementTotal, @CalculatedClosing, @Difference);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
DENY EXECUTE ON statement.IssueOfflineCore TO AvklareStatementRuntime, AvklareCaptureRuntime, AvklareVerificationRuntime;
