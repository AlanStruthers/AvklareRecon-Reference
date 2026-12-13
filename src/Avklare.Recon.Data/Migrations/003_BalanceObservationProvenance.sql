-- Existing rows never recorded these fields. Leave them unknown instead of inferring provenance.
ALTER TABLE capture.BalanceObservation ADD
    SourceKey varbinary(257) NULL,
    NetworkKey varbinary(257) NULL,
    AccountKey varbinary(257) NULL,
    CurrencyKey varbinary(257) NULL,
    IssuerKey varbinary(257) NULL,
    CONSTRAINT CK_BalanceObservation_Provenance CHECK
    (
        (SourceKey IS NULL AND NetworkKey IS NULL AND AccountKey IS NULL AND CurrencyKey IS NULL AND IssuerKey IS NULL)
        OR
        (SourceKey IS NOT NULL AND NetworkKey IS NOT NULL AND AccountKey IS NOT NULL AND CurrencyKey IS NOT NULL AND IssuerKey IS NOT NULL)
    );
GO
CREATE TYPE capture.BalanceObservations AS TABLE
(
    IsClosing bit NOT NULL PRIMARY KEY,
    SourceKey varbinary(257) NOT NULL,
    NetworkKey varbinary(257) NOT NULL,
    AccountKey varbinary(257) NOT NULL,
    CurrencyKey varbinary(257) NOT NULL,
    IssuerKey varbinary(257) NOT NULL,
    Sequence bigint NOT NULL,
    EvidenceKey varbinary(257) NOT NULL,
    Quantity nvarchar(max) NOT NULL
);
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
