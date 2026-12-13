CREATE PROCEDURE capture.StartRun
    @RunId uniqueidentifier, @SourceKey varbinary(257), @NetworkKey varbinary(257),
    @AccountKey varbinary(257), @CurrencyKey varbinary(257), @IssuerKey varbinary(257),
    @First bigint, @Last bigint, @IndependentReference varbinary(257), @Expected capture.RecordKeys READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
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
CREATE PROCEDURE capture.AppendPage
    @RunId uniqueidentifier, @PageNumber int, @RawPayload varbinary(max),
    @RequestMarker varbinary(max), @NextMarker varbinary(max),
    @First bigint, @Last bigint, @Records capture.RecordKeys READONLY, @Gaps capture.Intervals READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @runFirst bigint, @runLast bigint;
        SELECT @runFirst = FirstSequence, @runLast = LastSequence
        FROM capture.Run WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND State = 0;
        IF @runFirst IS NULL THROW 51001, 'Capture run is not open.', 1;
        IF @First < @runFirst OR @Last > @runLast OR EXISTS
            (SELECT 1 FROM @Gaps WHERE FirstSequence < @runFirst OR LastSequence > @runLast)
            THROW 51002, 'Page bounds or gaps are outside the request.', 1;
        IF @PageNumber <> 1 + ISNULL((SELECT MAX(PageNumber) FROM capture.Page WHERE RunId = @RunId), 0)
            THROW 51003, 'Page ordinal is not consecutive.', 1;
        INSERT capture.Page VALUES (@RunId, @PageNumber, @RawPayload, @RequestMarker, @NextMarker, @First, @Last);
        INSERT capture.PageRecord SELECT @RunId, @PageNumber, RecordKey FROM @Records;
        INSERT capture.Gap SELECT @RunId, @PageNumber, FirstSequence, LastSequence FROM @Gaps;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE capture.PostRecord
    @RunId uniqueidentifier, @RecordKey varbinary(257), @Sequence bigint,
    @RawPayload varbinary(max), @SourceKey varbinary(257), @NetworkKey varbinary(257), @Movements capture.Movements READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @network int, @state tinyint, @record bigint;
        SELECT @network = NetworkId, @state = State FROM capture.Run WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId;
        IF @network IS NULL THROW 51001, 'Unknown capture run.', 1;
        IF NOT EXISTS (SELECT 1 FROM capture.Network WHERE NetworkId = @network AND SourceKey = @SourceKey AND NetworkKey = @NetworkKey)
            THROW 51006, 'Record network does not match the run.', 1;
        IF @RawPayload IS NULL OR DATALENGTH(@RawPayload) = 0 OR @Sequence IS NULL
            THROW 51004, 'Record evidence and sequence are required.', 1;

        IF EXISTS (SELECT 1 FROM @Movements WHERE capture.IsQuantity(Quantity) <> 1)
            OR EXISTS (SELECT 1 FROM @Movements GROUP BY AccountKey, CurrencyKey, IssuerKey, ComponentKey HAVING COUNT_BIG(*) > 1)
            THROW 51004, 'Invalid movement quantity or duplicate movement identity.', 1;

        -- Lock the unique business key, including the missing-key range.
        SELECT @record = RecordId FROM capture.Record WITH (UPDLOCK, HOLDLOCK)
        WHERE NetworkId = @network AND RecordKey = @RecordKey;

        IF @record IS NOT NULL
        BEGIN
            IF EXISTS (SELECT 1 FROM capture.Record WHERE RecordId = @record AND
                (Sequence <> @Sequence OR DATALENGTH(RawPayload) <> DATALENGTH(@RawPayload) OR RawPayload <> @RawPayload))
                OR EXISTS
                (
                    SELECT AccountKey, CurrencyKey, IssuerKey, ComponentKey, Quantity FROM @Movements
                    EXCEPT
                    SELECT AccountKey, CurrencyKey, IssuerKey, ComponentKey, Quantity FROM capture.Movement WHERE RecordId = @record
                )
                OR EXISTS
                (
                    SELECT AccountKey, CurrencyKey, IssuerKey, ComponentKey, Quantity FROM capture.Movement WHERE RecordId = @record
                    EXCEPT
                    SELECT AccountKey, CurrencyKey, IssuerKey, ComponentKey, Quantity FROM @Movements
                )
                THROW 51005, 'Conflicting source evidence or movement set.', 1;
            IF EXISTS (SELECT 1 FROM capture.Member WHERE RunId = @RunId AND RecordId = @record)
            BEGIN
                COMMIT;
                RETURN;
            END;
        END;

        IF @state <> 0 THROW 51001, 'Capture run is not open.', 1;
        IF NOT EXISTS
        (
            SELECT 1 FROM capture.PageRecord pr
            JOIN capture.Page p ON p.RunId = pr.RunId AND p.PageNumber = pr.PageNumber
            WHERE pr.RunId = @RunId AND pr.RecordKey = @RecordKey AND @Sequence BETWEEN p.FirstSequence AND p.LastSequence
        )
            THROW 51006, 'Record is outside the persisted page manifest or bounds.', 1;

        IF @record IS NULL
        BEGIN
            INSERT capture.Record(NetworkId, RecordKey, Sequence, RawPayload)
            VALUES (@network, @RecordKey, @Sequence, @RawPayload);
            SET @record = CONVERT(bigint, SCOPE_IDENTITY());
            INSERT capture.Movement
            SELECT @record, AccountKey, CurrencyKey, IssuerKey, ComponentKey, Quantity FROM @Movements;
        END;
        INSERT capture.Member VALUES (@RunId, @record, @network);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE capture.FinalizeRun @RunId uniqueidentifier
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
        IF @reference IS NOT NULL AND NOT EXISTS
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
CREATE PROCEDURE capture.FailRun @RunId uniqueidentifier, @Diagnostic nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE capture.Run SET State = 2, Diagnostic = @Diagnostic WHERE RunId = @RunId AND State = 0;
END;
GO
CREATE PROCEDURE capture.SaveReconciliation
    @Id uniqueidentifier, @RunId uniqueidentifier,
    @CoverageStatus tinyint, @CoverageReasons int, @BalanceStatus tinyint, @BalanceReasons int,
    @OpeningKey varbinary(257), @OpeningQuantity nvarchar(max), @OpeningPayload varbinary(max),
    @ClosingKey varbinary(257), @ClosingQuantity nvarchar(max), @ClosingPayload varbinary(max),
    @MovementTotal nvarchar(max), @CalculatedClosing nvarchar(max), @Difference nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @first bigint, @last bigint, @openingId uniqueidentifier, @closingId uniqueidentifier;
        SELECT @first = FirstSequence, @last = LastSequence FROM capture.Run WHERE RunId = @RunId AND State IN (1,2);
        IF @first IS NULL THROW 51009, 'Reconciliation requires sealed capture membership.', 1;
        IF capture.IsQuantity(@MovementTotal) <> 1
            OR (@CalculatedClosing IS NOT NULL AND capture.IsQuantity(@CalculatedClosing) <> 1)
            OR (@Difference IS NOT NULL AND capture.IsQuantity(@Difference) <> 1)
            OR (@OpeningKey IS NULL AND @OpeningQuantity IS NOT NULL)
            OR (@ClosingKey IS NULL AND @ClosingQuantity IS NOT NULL)
            THROW 51004, 'Invalid reconciliation quantities.', 1;
        IF @OpeningKey IS NOT NULL
        BEGIN
            IF capture.IsQuantity(@OpeningQuantity) <> 1 THROW 51004, 'Invalid opening quantity.', 1;
            SET @openingId = NEWID();
            INSERT capture.BalanceObservation(ObservationId, RunId, Sequence, EvidenceKey, Quantity)
            VALUES (@openingId, @RunId, @first - 1, @OpeningKey, @OpeningQuantity);
        END;
        IF @ClosingKey IS NOT NULL
        BEGIN
            IF capture.IsQuantity(@ClosingQuantity) <> 1 THROW 51004, 'Invalid closing quantity.', 1;
            SET @closingId = NEWID();
            INSERT capture.BalanceObservation(ObservationId, RunId, Sequence, EvidenceKey, Quantity)
            VALUES (@closingId, @RunId, @last, @ClosingKey, @ClosingQuantity);
        END;
        INSERT capture.Reconciliation(ReconciliationId, RunId, CoverageStatus, CoverageReasons, BalanceStatus, BalanceReasons,
            OpeningId, ClosingId, OpeningEvidencePayload, ClosingEvidencePayload, MovementTotal, CalculatedClosing, Difference)
        VALUES (@Id, @RunId, @CoverageStatus, @CoverageReasons, @BalanceStatus, @BalanceReasons,
            @openingId, @closingId, @OpeningPayload, @ClosingPayload, @MovementTotal, @CalculatedClosing, @Difference);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END;
