CREATE SCHEMA binding AUTHORIZATION dbo;
GO
CREATE ROLE AvklareBindingRuntime;
GO
CREATE TABLE binding.Assessment
(
    OperationId uniqueidentifier PRIMARY KEY,
    VerificationId uniqueidentifier NOT NULL REFERENCES verification.Publication(OperationId),
    Eligible bit NOT NULL,
    Reason varchar(80) NOT NULL,
    Evidence nvarchar(max) NOT NULL,
    Digest binary(32) NOT NULL,
    PublishedUtc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
    CHECK (ISJSON(Evidence)=1 AND DATALENGTH(Evidence) BETWEEN 2 AND 2097152
        AND Digest=HASHBYTES('SHA2_256',CONVERT(varbinary(max),Evidence)))
);
CREATE TABLE binding.Asset
(
    OperationId uniqueidentifier NOT NULL REFERENCES binding.Assessment(OperationId),
    ReconciliationId uniqueidentifier NOT NULL REFERENCES capture.Reconciliation(ReconciliationId),
    OpeningId uniqueidentifier NOT NULL REFERENCES capture.BalanceObservation(ObservationId),
    ClosingId uniqueidentifier NOT NULL REFERENCES capture.BalanceObservation(ObservationId),
    PRIMARY KEY (OperationId,ReconciliationId)
);
CREATE TABLE binding.StatementEvidence
(
    StatementId uniqueidentifier PRIMARY KEY REFERENCES statement.Snapshot(StatementId),
    OperationId uniqueidentifier NOT NULL,
    ReconciliationId uniqueidentifier NOT NULL,
    FOREIGN KEY (OperationId,ReconciliationId) REFERENCES binding.Asset(OperationId,ReconciliationId),
    UNIQUE (OperationId,ReconciliationId)
);
GO
CREATE PROCEDURE binding.Publish
    @OperationId uniqueidentifier, @VerificationId uniqueidentifier,
    @Proof nvarchar(max), @Detail nvarchar(max), @Digest varbinary(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @evidence nvarchar(max)=COALESCE(@Proof,@Detail);
    IF @OperationId IS NULL OR @OperationId='00000000-0000-0000-0000-000000000000'
        OR @VerificationId IS NULL OR (@Proof IS NULL AND @Detail IS NULL) OR (@Proof IS NOT NULL AND @Detail IS NOT NULL)
        OR ISJSON(@evidence)<>1 OR DATALENGTH(@evidence) NOT BETWEEN 2 AND 2097152
        OR @Digest IS NULL OR DATALENGTH(@Digest)<>32 OR HASHBYTES('SHA2_256',CONVERT(varbinary(max),@evidence))<>@Digest
        THROW 51500, 'Invalid bounded reconciliation binding.',1;

    IF @Proof IS NOT NULL AND USER_NAME()<>'dbo' AND ISNULL(IS_ROLEMEMBER('db_owner'),0)<>1
        THROW 51501, 'Deterministic eligibility requires test database administration.',1;

    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @manifest nvarchar(max)=(SELECT Manifest FROM verification.Publication WHERE OperationId=@VerificationId);
        IF @manifest IS NULL THROW 51500, 'Immutable verification publication is missing.',1;
        DECLARE @policy nvarchar(128)=JSON_VALUE(@manifest,'$.policy'), @eligible bit=0,
            @reason varchar(80)='OperationalCorroborationUnavailable';
        IF @Proof IS NULL AND ISNULL(@policy,'')<>'xrpl-testnet-v1'
            THROW 51501, 'Operational diagnostics require the public Testnet policy.',1;
        IF @Proof IS NOT NULL AND (ISNULL(@policy,'')<>'deterministic-test-v1' OR
            ISNULL(JSON_VALUE(@manifest,'$.outcome'),'')<>'completed' OR
            ISNULL(JSON_VALUE(@manifest,'$.trust'),'')<>'corroborated' OR
            ISNULL(JSON_VALUE(@manifest,'$.coverage'),'')<>'complete')
            THROW 51501, 'Eligibility requires completed corroborated deterministic verification.',1;

        IF EXISTS (SELECT 1 FROM binding.Assessment WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@OperationId)
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId
                AND VerificationId=@VerificationId AND Eligible=CASE WHEN @Proof IS NULL THEN 0 ELSE 1 END
                AND Digest=@Digest AND DATALENGTH(Evidence)=DATALENGTH(@evidence)
                AND CONVERT(varbinary(max),Evidence)=CONVERT(varbinary(max),@evidence))
                THROW 51502,'Conflicting reconciliation binding operation.',1;
        END
        ELSE
        BEGIN
            DECLARE @assets TABLE (ReconciliationId uniqueidentifier PRIMARY KEY, OpeningId uniqueidentifier, ClosingId uniqueidentifier);
            IF @Proof IS NOT NULL
            BEGIN
                DECLARE @networkText nvarchar(4000)=JSON_VALUE(@Proof,'$.network') COLLATE Latin1_General_100_BIN2,
                    @accountText nvarchar(4000)=JSON_VALUE(@Proof,'$.account') COLLATE Latin1_General_100_BIN2,
                    @first bigint=TRY_CONVERT(bigint,JSON_VALUE(@Proof,'$.first')),
                    @last bigint=TRY_CONVERT(bigint,JSON_VALUE(@Proof,'$.last'));
                IF @networkText IS NULL OR @networkText NOT LIKE N'mission013-fixture-%' COLLATE Latin1_General_100_BIN2
                    OR DATALENGTH(@networkText)>256 OR @accountText IS NULL OR DATALENGTH(@accountText) NOT BETWEEN 2 AND 256
                    OR @first IS NULL OR @last IS NULL OR @first<2 OR @last>4294967295 OR @last<@first OR @last-@first>=32
                    OR ISNULL(JSON_VALUE(@manifest,'$.fixtureBinding.network'),'') COLLATE Latin1_General_100_BIN2<>@networkText
                    OR ISNULL(JSON_VALUE(@manifest,'$.accounts[0]'),'') COLLATE Latin1_General_100_BIN2<>@accountText
                    OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@manifest,'$.first')),0)<>@first
                    OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@manifest,'$.last')),0)<>@last
                    OR JSON_QUERY(@manifest,'$.fixtureBinding.headers') IS NULL OR JSON_QUERY(@Proof,'$.headers') IS NULL
                    OR JSON_QUERY(@manifest,'$.fixtureBinding.records') IS NULL OR JSON_QUERY(@Proof,'$.records') IS NULL
                    OR CONVERT(varbinary(max),JSON_QUERY(@manifest,'$.fixtureBinding.headers'))<>
                        CONVERT(varbinary(max),JSON_QUERY(@Proof,'$.headers'))
                    OR CONVERT(varbinary(max),JSON_QUERY(@manifest,'$.fixtureBinding.records'))<>
                        CONVERT(varbinary(max),JSON_QUERY(@Proof,'$.records'))
                    THROW 51503,'Verification and binding history or account differ.',1;

                DECLARE @pins TABLE (Ledger bigint PRIMARY KEY, Hash varchar(64) COLLATE Latin1_General_100_BIN2,
                    ParentHash varchar(64) COLLATE Latin1_General_100_BIN2, Root varchar(64) COLLATE Latin1_General_100_BIN2);
                INSERT @pins SELECT Ledger,Hash,ParentHash,Root FROM OPENJSON(@Proof,'$.headers') WITH
                    (Ledger bigint '$.ledger', Hash varchar(64) '$.hash', ParentHash varchar(64) '$.parentHash',
                        Root varchar(64) '$.transactionRoot');
                IF (SELECT COUNT(*) FROM @pins)<>@last-@first+2 OR EXISTS(
                    SELECT 1 FROM @pins p LEFT JOIN @pins prev ON prev.Ledger=p.Ledger-1
                    WHERE p.Ledger NOT BETWEEN @first-1 AND @last
                        OR ISNULL(DATALENGTH(p.Hash),0)<>64 OR TRY_CONVERT(binary(32),p.Hash,2) IS NULL
                        OR ISNULL(DATALENGTH(p.ParentHash),0)<>64 OR TRY_CONVERT(binary(32),p.ParentHash,2) IS NULL
                        OR ISNULL(DATALENGTH(p.Root),0)<>64 OR TRY_CONVERT(binary(32),p.Root,2) IS NULL
                        OR (p.Ledger>@first-1 AND (prev.Hash IS NULL OR p.ParentHash<>prev.Hash)))
                    THROW 51503,'The pinned financial ledger chain is incomplete.',1;

                DECLARE @records TABLE (RecordKey varbinary(257) PRIMARY KEY, Ledger bigint,
                    Hash varchar(64) COLLATE Latin1_General_100_BIN2,
                    TxIndex bigint, UNIQUE(Ledger,TxIndex));
                IF (SELECT COUNT(*) FROM OPENJSON(@Proof,'$.records'))>4096 OR EXISTS(
                    SELECT 1 FROM OPENJSON(@Proof,'$.records') WITH (Id nvarchar(4000) '$.id',
                      TxDigest varchar(4000) '$.transactionSha256',MetaDigest varchar(4000) '$.metadataSha256')
                    WHERE ISNULL(DATALENGTH(Id),0)<>128 OR TRY_CONVERT(binary(32),Id,2) IS NULL
                      OR ISNULL(DATALENGTH(TxDigest),0)<>64 OR TRY_CONVERT(binary(32),TxDigest,2) IS NULL
                      OR ISNULL(DATALENGTH(MetaDigest),0)<>64 OR TRY_CONVERT(binary(32),MetaDigest,2) IS NULL)
                    THROW 51503,'Invalid authenticated transaction identities.',1;
                INSERT @records
                    SELECT CONVERT(varbinary(256),Id)+0x01,Ledger,Hash,TxIndex
                    FROM OPENJSON(@Proof,'$.records') WITH
                        (Id nvarchar(64) '$.id', Ledger bigint '$.ledger',Hash varchar(64) '$.ledgerHash',
                         TxIndex bigint '$.transactionIndex');
                IF EXISTS (SELECT 1 FROM @records r LEFT JOIN @pins p ON p.Ledger=r.Ledger AND p.Hash=r.Hash
                    WHERE r.Ledger IS NULL OR r.Ledger NOT BETWEEN @first AND @last OR
                        r.TxIndex IS NULL OR r.TxIndex NOT BETWEEN 0 AND 4294967295 OR p.Hash IS NULL)
                    THROW 51503,'An authenticated record has the wrong ledger anchor.',1;

                DECLARE @account varbinary(257)=CONVERT(varbinary(256),@accountText)+0x01,
                    @network varbinary(257)=CONVERT(varbinary(256),@networkText)+0x01,
                    @source varbinary(257)=CONVERT(varbinary(256),N'offline-fixture')+0x01;
                DECLARE @lines TABLE (ReconciliationId uniqueidentifier PRIMARY KEY, CurrencyKey varbinary(257) NOT NULL,
                    IssuerKey varbinary(257) NOT NULL, Document nvarchar(max) NOT NULL, UNIQUE (CurrencyKey,IssuerKey));
                IF (SELECT COUNT(*) FROM OPENJSON(@Proof,'$.assets')) NOT BETWEEN 1 AND 16 OR EXISTS (
                    SELECT 1 FROM OPENJSON(@Proof,'$.assets') WHERE [type]<>5
                        OR ISNULL(DATALENGTH(JSON_VALUE(value,'$.currency')),0) NOT BETWEEN 2 AND 256
                        OR ISNULL(DATALENGTH(JSON_VALUE(value,'$.issuer')),0)>256)
                    THROW 51503,'The explicit financial asset set is invalid.',1;
                INSERT @lines SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(value,'$.reconciliationId')),
                    CONVERT(varbinary(256),JSON_VALUE(value,'$.currency'))+0x01,
                    COALESCE(CONVERT(varbinary(256),JSON_VALUE(value,'$.issuer'))+0x01,0x),value
                    FROM OPENJSON(@Proof,'$.assets');
                INSERT @assets
                    SELECT l.ReconciliationId, r.OpeningId,r.ClosingId FROM @lines l
                    JOIN capture.Reconciliation r ON r.ReconciliationId=l.ReconciliationId
                    JOIN capture.Run c ON c.RunId=r.RunId AND c.State=1
                    JOIN capture.Network n ON n.NetworkId=c.NetworkId AND n.SourceKey=@source AND n.NetworkKey=@network
                    JOIN capture.BalanceObservation o ON o.ObservationId=r.OpeningId AND o.RunId=c.RunId
                    JOIN capture.BalanceObservation z ON z.ObservationId=r.ClosingId AND z.RunId=c.RunId
                    WHERE c.AccountKey=@account AND c.CurrencyKey=l.CurrencyKey AND c.IssuerKey=l.IssuerKey
                        AND c.FirstSequence=@first AND c.LastSequence=@last
                        AND r.CoverageStatus=2 AND r.CoverageReasons=0 AND r.BalanceStatus=1 AND r.BalanceReasons=0
                        AND r.Difference='0' AND r.CalculatedClosing COLLATE Latin1_General_100_BIN2=z.Quantity COLLATE Latin1_General_100_BIN2
                        AND o.SourceKey=@source AND z.SourceKey=@source AND o.NetworkKey=@network AND z.NetworkKey=@network
                        AND o.AccountKey=@account AND z.AccountKey=@account AND o.CurrencyKey=l.CurrencyKey AND z.CurrencyKey=l.CurrencyKey
                        AND o.IssuerKey=l.IssuerKey AND z.IssuerKey=l.IssuerKey
                        AND o.Sequence=@first-1 AND z.Sequence=@last
                        AND DATALENGTH(JSON_VALUE(l.Document,'$.opening.evidenceId')) BETWEEN 2 AND 256
                        AND DATALENGTH(JSON_VALUE(l.Document,'$.closing.evidenceId')) BETWEEN 2 AND 256
                        AND o.EvidenceKey=CONVERT(varbinary(256),JSON_VALUE(l.Document,'$.opening.evidenceId'))+0x01
                        AND z.EvidenceKey=CONVERT(varbinary(256),JSON_VALUE(l.Document,'$.closing.evidenceId'))+0x01
                        AND o.Quantity COLLATE Latin1_General_100_BIN2=JSON_VALUE(l.Document,'$.opening.quantity') COLLATE Latin1_General_100_BIN2
                        AND z.Quantity COLLATE Latin1_General_100_BIN2=JSON_VALUE(l.Document,'$.closing.quantity') COLLATE Latin1_General_100_BIN2;
                IF (SELECT COUNT(*) FROM @assets)<>(SELECT COUNT(*) FROM @lines)
                    THROW 51504,'Sealed financial capture or balance agreement does not match the proof.',1;

                IF EXISTS (
                    SELECT 1 FROM @lines l JOIN capture.Reconciliation r ON r.ReconciliationId=l.ReconciliationId
                    WHERE EXISTS(SELECT RecordKey,Ledger,Hash,TxIndex FROM @records EXCEPT
                        SELECT t.RecordKey,t.Sequence,JSON_VALUE(j.Raw,'$.ledger_hash') COLLATE Latin1_General_100_BIN2,
                            TRY_CONVERT(bigint,JSON_VALUE(j.Raw,'$.meta.TransactionIndex'))
                        FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId
                        CROSS APPLY (VALUES (CONVERT(nvarchar(max),t.RawPayload))) j(Raw)
                        WHERE m.RunId=r.RunId)
                    OR EXISTS(SELECT t.RecordKey FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId
                        WHERE m.RunId=r.RunId EXCEPT SELECT RecordKey FROM @records))
                    THROW 51504,'Authenticated transaction membership or provenance differs from capture.',1;

                DECLARE @moves TABLE (ReconciliationId uniqueidentifier,RecordKey varbinary(257),ComponentKey varbinary(257),
                    Quantity nvarchar(386) COLLATE Latin1_General_100_BIN2, PRIMARY KEY(ReconciliationId,RecordKey,ComponentKey));
                IF EXISTS(SELECT 1 FROM @lines l CROSS APPLY OPENJSON(l.Document,'$.movements') WITH
                    (Id nvarchar(4000) '$.recordId', Component nvarchar(4000) '$.component', Quantity nvarchar(4000) '$.quantity') j
                    WHERE ISNULL(DATALENGTH(Id),0)<>128 OR ISNULL(DATALENGTH(Component),0) NOT BETWEEN 2 AND 256
                        OR Quantity IS NULL OR capture.IsQuantity(Quantity)<>1 OR Quantity='0')
                    THROW 51504,'Invalid normalized movement evidence.',1;
                INSERT @moves SELECT l.ReconciliationId,CONVERT(varbinary(256),j.Id)+0x01,
                    CONVERT(varbinary(256),j.Component)+0x01,j.Quantity FROM @lines l
                    CROSS APPLY OPENJSON(l.Document,'$.movements') WITH
                      (Id nvarchar(64) '$.recordId', Component nvarchar(128) '$.component', Quantity nvarchar(386) '$.quantity') j;
                DECLARE @captured TABLE (ReconciliationId uniqueidentifier,RecordKey varbinary(257),
                    ComponentKey varbinary(257),Quantity nvarchar(386) COLLATE Latin1_General_100_BIN2);
                INSERT @captured SELECT l.ReconciliationId,t.RecordKey,m.ComponentKey,m.Quantity FROM @lines l
                    JOIN capture.Reconciliation r ON r.ReconciliationId=l.ReconciliationId
                    JOIN capture.Member c ON c.RunId=r.RunId JOIN capture.Record t ON t.RecordId=c.RecordId
                    JOIN capture.Movement m ON m.RecordId=t.RecordId AND m.AccountKey=@account
                    AND m.CurrencyKey=l.CurrencyKey AND m.IssuerKey=l.IssuerKey;
                IF EXISTS (SELECT * FROM @moves EXCEPT SELECT * FROM @captured) OR
                    EXISTS (SELECT * FROM @captured EXCEPT SELECT * FROM @moves) OR EXISTS (
                        SELECT 1 FROM @lines l JOIN capture.Reconciliation r ON r.ReconciliationId=l.ReconciliationId
                        JOIN capture.Member c ON c.RunId=r.RunId
                        JOIN capture.Movement m ON m.RecordId=c.RecordId AND m.AccountKey=@account
                        WHERE NOT EXISTS(SELECT 1 FROM @lines included WHERE included.CurrencyKey=m.CurrencyKey
                            AND included.IssuerKey=m.IssuerKey))
                    THROW 51504,'Exact normalized movement sets differ.',1;

                IF EXISTS (SELECT 1 FROM @lines l CROSS APPLY
                    (VALUES (@first-1,JSON_QUERY(l.Document,'$.opening')),(@last,JSON_QUERY(l.Document,'$.closing'))) b(Ledger,Doc)
                    JOIN @pins p ON p.Ledger=b.Ledger
                    WHERE ISNULL(TRY_CONVERT(bigint,JSON_VALUE(b.Doc,'$.ledger')),0)<>b.Ledger
                        OR ISNULL(JSON_VALUE(b.Doc,'$.hash'),'') COLLATE Latin1_General_100_BIN2<>p.Hash
                        OR (SELECT COUNT(*) FROM OPENJSON(b.Doc,'$.sources'))<>2
                        OR (SELECT COUNT(DISTINCT JSON_VALUE(value,'$.endpoint')) FROM OPENJSON(b.Doc,'$.sources'))<>2
                        OR (SELECT COUNT(DISTINCT JSON_VALUE(value,'$.operator')) FROM OPENJSON(b.Doc,'$.sources'))<>2
                        OR (SELECT COUNT(DISTINCT JSON_VALUE(value,'$.backend')) FROM OPENJSON(b.Doc,'$.sources'))<>2
                        OR (SELECT COUNT(DISTINCT JSON_VALUE(value,'$.session')) FROM OPENJSON(b.Doc,'$.sources'))<>2
                        OR (SELECT COUNT(DISTINCT JSON_VALUE(value,'$.status')) FROM OPENJSON(b.Doc,'$.sources'))<>1
                        OR EXISTS(SELECT 1 FROM OPENJSON(b.Doc,'$.sources') s
                            WHERE ISNULL(JSON_VALUE(s.value,'$.ledgerHash'),'') COLLATE Latin1_General_100_BIN2<>p.Hash
                                OR ISNULL(JSON_VALUE(s.value,'$.quantity'),'!')<>JSON_VALUE(b.Doc,'$.quantity')
                                OR ISNULL(JSON_VALUE(s.value,'$.status'),'') NOT IN ('Observed','AccountAbsent','TrustLineAbsent')
                                OR (JSON_VALUE(s.value,'$.status')<>'Observed' AND JSON_VALUE(s.value,'$.quantity')<>'0')
                                OR NOT EXISTS(SELECT 1 FROM OPENJSON(s.value,'$.transcript'))
                                OR NOT EXISTS(SELECT 1 FROM OPENJSON(@manifest,'$.endpoints') e
                                    WHERE JSON_VALUE(e.value,'$.endpoint')=JSON_VALUE(s.value,'$.endpoint')
                                      AND JSON_VALUE(e.value,'$.operator')=JSON_VALUE(s.value,'$.operator')
                                      AND JSON_VALUE(e.value,'$.backend')=JSON_VALUE(s.value,'$.backend'))))
                    THROW 51505,'Independently sourced historical balance evidence is incomplete or mismatched.',1;
                SET @eligible=1;
                SET @reason='DeterministicFixtureOnly';
            END;
            INSERT binding.Assessment(OperationId,VerificationId,Eligible,Reason,Evidence,Digest)
                VALUES(@OperationId,@VerificationId,@eligible,@reason,@evidence,@Digest);
            INSERT binding.Asset SELECT @OperationId,ReconciliationId,OpeningId,ClosingId FROM @assets;
        END;
        COMMIT;
        SELECT OperationId,Eligible,Reason FROM binding.Assessment WHERE OperationId=@OperationId;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE binding.IssueFixture
    @AssessmentId uniqueidentifier, @StatementId uniqueidentifier, @ReconciliationId uniqueidentifier,
    @PeriodStart datetimeoffset(7), @PeriodEnd datetimeoffset(7), @Metadata nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF USER_NAME()<>'dbo' AND ISNULL(IS_ROLEMEMBER('db_owner'),0)<>1
        THROW 51501,'Deterministic bound issuance requires test database administration.',1;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @source varbinary(257), @network varbinary(257), @account varbinary(257), @currency varbinary(257),
            @issuer varbinary(257), @first bigint, @last bigint;
        SELECT @source=n.SourceKey,@network=n.NetworkKey,@account=c.AccountKey,@currency=c.CurrencyKey,
            @issuer=c.IssuerKey,@first=c.FirstSequence,@last=c.LastSequence
        FROM binding.Assessment a JOIN verification.Publication p ON p.OperationId=a.VerificationId
        JOIN binding.Asset b ON b.OperationId=a.OperationId AND b.ReconciliationId=@ReconciliationId
        JOIN capture.Reconciliation r ON r.ReconciliationId=b.ReconciliationId
            AND r.OpeningId=b.OpeningId AND r.ClosingId=b.ClosingId AND r.BalanceStatus=1 AND r.BalanceReasons=0
        JOIN capture.Run c ON c.RunId=r.RunId AND c.State=1 JOIN capture.Network n ON n.NetworkId=c.NetworkId
        WHERE a.OperationId=@AssessmentId AND a.Eligible=1 AND a.Reason='DeterministicFixtureOnly'
            AND JSON_VALUE(p.Manifest,'$.policy')='deterministic-test-v1'
            AND n.SourceKey=CONVERT(varbinary(256),N'offline-fixture')+0x01
            AND SUBSTRING(n.NetworkKey,1,38)=CONVERT(varbinary(38),N'mission013-fixture-');
        IF @source IS NULL THROW 51506,'No eligible bound deterministic reconciliation.',1;
        IF EXISTS(SELECT 1 FROM binding.StatementEvidence WITH (UPDLOCK,HOLDLOCK)
            WHERE (StatementId=@StatementId OR (OperationId=@AssessmentId AND ReconciliationId=@ReconciliationId))
                AND (StatementId<>@StatementId OR OperationId<>@AssessmentId OR ReconciliationId<>@ReconciliationId))
            THROW 51502,'Conflicting bound statement operation.',1;
        EXEC statement.IssueOfflineCore @StatementId,@ReconciliationId,1,@source,@network,@account,@currency,
            @issuer,@first,@last,@PeriodStart,@PeriodEnd,@Metadata,NULL,@AssessmentId;
        IF NOT EXISTS(SELECT 1 FROM binding.StatementEvidence WHERE StatementId=@StatementId)
            INSERT binding.StatementEvidence VALUES(@StatementId,@AssessmentId,@ReconciliationId);
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE TRIGGER binding.AssessmentImmutable ON binding.Assessment AFTER UPDATE,DELETE AS
BEGIN
    IF EXISTS (SELECT 1 FROM deleted) THROW 51507,'Finalized reconciliation assessments are immutable.',1;
END;
GO
CREATE TRIGGER binding.AssetImmutable ON binding.Asset AFTER UPDATE,DELETE AS
BEGIN
    IF EXISTS (SELECT 1 FROM deleted) THROW 51507,'Finalized bound assets are immutable.',1;
END;
GO
CREATE TRIGGER binding.StatementEvidenceImmutable ON binding.StatementEvidence AFTER UPDATE,DELETE AS
BEGIN
    IF EXISTS (SELECT 1 FROM deleted) THROW 51507,'Bound statement evidence is immutable.',1;
END;
GO
GRANT EXECUTE ON binding.Publish TO AvklareBindingRuntime;
DENY INSERT, UPDATE, DELETE ON SCHEMA::binding TO AvklareBindingRuntime, AvklareCaptureRuntime,
    AvklareVerificationRuntime, AvklareStatementRuntime;
