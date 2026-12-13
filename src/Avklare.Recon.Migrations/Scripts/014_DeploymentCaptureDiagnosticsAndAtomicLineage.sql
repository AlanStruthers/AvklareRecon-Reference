SET NOCOUNT ON;
-- Deployment authorization is supplied by the separately guarded migration runner.
IF ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentStream')),N'')<>N'avklare-curated-v1'
    OR ISNULL(CONVERT(nvarchar(32),SESSION_CONTEXT(N'AvklareDeploymentOperation')),N'') NOT IN (N'Initialize',N'Upgrade')
    OR LOWER(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))) COLLATE Latin1_General_100_BIN2 <>
       LOWER(ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentServer')),N'')) COLLATE Latin1_General_100_BIN2
    OR DB_NAME() COLLATE Latin1_General_100_BIN2 <> ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentDatabase')),N'') COLLATE Latin1_General_100_BIN2
    OR USER_NAME() COLLATE Latin1_General_100_BIN2 <> ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentPrincipal')),N'') COLLATE Latin1_General_100_BIN2
    THROW 51600,'Unauthorized deployment migration target or operation.',1;
DECLARE @cycle bit=0;
;WITH ancestry AS (
 SELECT OperationId AS Origin,ParentOperationId AS Ancestor,
   CONVERT(varchar(max),'|'+CONVERT(varchar(36),OperationId)+'|') AS Path,0 AS Cycle
 FROM binding.Lineage
 UNION ALL
 SELECT a.Origin,l.ParentOperationId,a.Path+CONVERT(varchar(36),a.Ancestor)+'|',
   CASE WHEN CHARINDEX('|'+CONVERT(varchar(36),a.Ancestor)+'|',a.Path)>0 THEN 1 ELSE 0 END
 FROM ancestry a JOIN binding.Lineage l ON l.OperationId=a.Ancestor WHERE a.Cycle=0
)
SELECT @cycle=1 FROM ancestry WHERE Cycle=1 OPTION(MAXRECURSION 0);
IF @cycle=1 THROW 51520,'Existing circular binding lineage; stop without repairing history.',1;

GO
CREATE PROCEDURE binding.PublishCore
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
DENY EXECUTE ON binding.PublishCore TO AvklareBindingRuntime,AvklareCaptureRuntime,AvklareVerificationRuntime,AvklareStatementRuntime;
GO
ALTER PROCEDURE binding.Publish
    @OperationId uniqueidentifier,@VerificationId uniqueidentifier,@Proof nvarchar(max),@Detail nvarchar(max),@Digest varbinary(max)
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    IF @Proof IS NULL AND JSON_VALUE(@Detail,'$.kind')='capture-diagnostic-v2'
        THROW 51522,'Capture diagnostics require their dedicated publication procedure.',1;
    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @lock int;
        EXEC @lock=sys.sp_getapplock @Resource='AvklareBindingPublication',@LockMode='Exclusive',
            @LockOwner='Transaction',@LockTimeout=30000;
        IF @lock<0 THROW 51521,'Unable to serialize binding publication.',1;

        IF EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId)
            THROW 51502,'Linked assessment requires its original parent on retry.',1;
        EXEC binding.PublishCore @OperationId,@VerificationId,@Proof,@Detail,@Digest;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        THROW;
    END CATCH;
END;

GO
ALTER PROCEDURE binding.PublishReverification
    @OperationId uniqueidentifier, @VerificationId uniqueidentifier, @ParentOperationId uniqueidentifier,
    @Proof nvarchar(max), @Digest varbinary(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @ParentOperationId IS NULL OR @ParentOperationId=@OperationId OR @Proof IS NULL
        THROW 51508,'Linked reverification requires a distinct parent and complete fixture proof.',1;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @lock int;
        EXEC @lock=sys.sp_getapplock @Resource='AvklareBindingPublication',@LockMode='Exclusive',
            @LockOwner='Transaction',@LockTimeout=30000;
        IF @lock<0 THROW 51521,'Unable to serialize binding publication.',1;

        IF NOT EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@ParentOperationId)
            THROW 51508,'Reverification parent must already exist.',1;
        IF EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId)
            AND NOT EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId AND ParentOperationId=@ParentOperationId)
            THROW 51502,'Retrospective parenting or conflicting lineage is prohibited.',1;

        EXEC binding.PublishCore @OperationId,@VerificationId,@Proof,NULL,@Digest;
        IF NOT EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId AND Eligible=1)
            OR NOT EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@ParentOperationId AND Eligible=1)
            THROW 51508,'Only complete deterministic assessments can be linked.',1;
        DECLARE @current nvarchar(max)=(SELECT Evidence FROM binding.Assessment WHERE OperationId=@OperationId),
            @parent nvarchar(max)=(SELECT Evidence FROM binding.Assessment WHERE OperationId=@ParentOperationId);
        IF ISNULL(JSON_VALUE(@current,'$.network'),'') COLLATE Latin1_General_100_BIN2<>
               ISNULL(JSON_VALUE(@parent,'$.network'),'') COLLATE Latin1_General_100_BIN2
            OR ISNULL(JSON_VALUE(@current,'$.account'),'') COLLATE Latin1_General_100_BIN2<>
               ISNULL(JSON_VALUE(@parent,'$.account'),'') COLLATE Latin1_General_100_BIN2
            OR TRY_CONVERT(bigint,JSON_VALUE(@current,'$.first'))<>TRY_CONVERT(bigint,JSON_VALUE(@parent,'$.first'))
            OR TRY_CONVERT(bigint,JSON_VALUE(@current,'$.last'))<>TRY_CONVERT(bigint,JSON_VALUE(@parent,'$.last'))
            OR CONVERT(varbinary(max),JSON_QUERY(@current,'$.headers'))<>
               CONVERT(varbinary(max),JSON_QUERY(@parent,'$.headers'))
            OR CONVERT(varbinary(max),JSON_QUERY(@current,'$.records'))<>
               CONVERT(varbinary(max),JSON_QUERY(@parent,'$.records'))
            OR EXISTS(SELECT JSON_VALUE(value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.opening.ledger')),
                    JSON_VALUE(value,'$.opening.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.opening.quantity') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.closing.ledger')),
                    JSON_VALUE(value,'$.closing.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.closing.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@current,'$.assets')
                EXCEPT
                SELECT JSON_VALUE(value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.opening.ledger')),
                    JSON_VALUE(value,'$.opening.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.opening.quantity') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.closing.ledger')),
                    JSON_VALUE(value,'$.closing.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.closing.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@parent,'$.assets'))
            OR EXISTS(SELECT JSON_VALUE(value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.opening.ledger')),
                    JSON_VALUE(value,'$.opening.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.opening.quantity') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.closing.ledger')),
                    JSON_VALUE(value,'$.closing.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.closing.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@parent,'$.assets')
                EXCEPT
                SELECT JSON_VALUE(value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.opening.ledger')),
                    JSON_VALUE(value,'$.opening.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.opening.quantity') COLLATE Latin1_General_100_BIN2,
                    TRY_CONVERT(bigint,JSON_VALUE(value,'$.closing.ledger')),
                    JSON_VALUE(value,'$.closing.hash') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(value,'$.closing.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@current,'$.assets'))
            OR EXISTS(SELECT JSON_VALUE(a.value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(a.value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.recordId') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.component') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@current,'$.assets') a CROSS APPLY OPENJSON(a.value,'$.movements') m
                EXCEPT
                SELECT JSON_VALUE(a.value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(a.value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.recordId') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.component') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@parent,'$.assets') a CROSS APPLY OPENJSON(a.value,'$.movements') m)
            OR EXISTS(SELECT JSON_VALUE(a.value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(a.value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.recordId') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.component') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@parent,'$.assets') a CROSS APPLY OPENJSON(a.value,'$.movements') m
                EXCEPT
                SELECT JSON_VALUE(a.value,'$.currency') COLLATE Latin1_General_100_BIN2,
                    ISNULL(JSON_VALUE(a.value,'$.issuer'),'') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.recordId') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.component') COLLATE Latin1_General_100_BIN2,
                    JSON_VALUE(m.value,'$.quantity') COLLATE Latin1_General_100_BIN2
                FROM OPENJSON(@current,'$.assets') a CROSS APPLY OPENJSON(a.value,'$.movements') m)
            THROW 51508,'Reverification history, boundaries, assets or exact movements differ from its parent.',1;
        IF EXISTS(SELECT 1 FROM binding.Lineage WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@OperationId)
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId
                AND ParentOperationId=@ParentOperationId)
                THROW 51502,'Conflicting reverification lineage.',1;
        END
        ELSE INSERT binding.Lineage(OperationId,ParentOperationId) VALUES(@OperationId,@ParentOperationId);
        COMMIT;
        SELECT OperationId,Eligible,Reason FROM binding.Assessment WHERE OperationId=@OperationId;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE TABLE binding.DiagnosticCapture
(
    OperationId uniqueidentifier NOT NULL REFERENCES binding.Assessment(OperationId),
    ReconciliationId uniqueidentifier NOT NULL REFERENCES capture.Reconciliation(ReconciliationId),
    RunId uniqueidentifier NOT NULL REFERENCES capture.Run(RunId),
    OpeningId uniqueidentifier NULL,ClosingId uniqueidentifier NULL,
    PRIMARY KEY(OperationId,ReconciliationId),
    FOREIGN KEY(OpeningId,RunId) REFERENCES capture.BalanceObservation(ObservationId,RunId),
    FOREIGN KEY(ClosingId,RunId) REFERENCES capture.BalanceObservation(ObservationId,RunId)
);
GO
CREATE TRIGGER binding.DiagnosticCaptureImmutable ON binding.DiagnosticCapture AFTER UPDATE,DELETE AS
BEGIN
    IF EXISTS(SELECT 1 FROM deleted) THROW 51507,'Diagnostic capture references are immutable.',1;
END;
GO
CREATE PROCEDURE binding.ReadCapture @ReconciliationId uniqueidentifier AS
BEGIN
    SET NOCOUNT ON;
    SELECT (SELECT r.ReconciliationId,c.RunId,
        CONVERT(nvarchar(128),SUBSTRING(n.SourceKey,1,DATALENGTH(n.SourceKey)-1)) source,
        CONVERT(nvarchar(128),SUBSTRING(n.NetworkKey,1,DATALENGTH(n.NetworkKey)-1)) network,
        CONVERT(nvarchar(128),SUBSTRING(c.AccountKey,1,DATALENGTH(c.AccountKey)-1)) account,
        CONVERT(nvarchar(128),SUBSTRING(c.CurrencyKey,1,DATALENGTH(c.CurrencyKey)-1)) currency,
        CASE WHEN DATALENGTH(c.IssuerKey)>0 THEN CONVERT(nvarchar(128),SUBSTRING(c.IssuerKey,1,DATALENGTH(c.IssuerKey)-1)) END issuer,
        c.FirstSequence first,c.LastSequence last,c.State state,
        JSON_QUERY((SELECT o.ObservationId,o.Sequence ledger,o.Quantity quantity,
            CONVERT(nvarchar(128),SUBSTRING(o.EvidenceKey,1,DATALENGTH(o.EvidenceKey)-1)) evidenceId
            WHERE o.ObservationId IS NOT NULL FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)) opening,
        JSON_QUERY((SELECT z.ObservationId,z.Sequence ledger,z.Quantity quantity,
            CONVERT(nvarchar(128),SUBSTRING(z.EvidenceKey,1,DATALENGTH(z.EvidenceKey)-1)) evidenceId
            WHERE z.ObservationId IS NOT NULL FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)) closing,
        CONVERT(nvarchar(max),r.OpeningEvidencePayload) openingPayload,CONVERT(nvarchar(max),r.ClosingEvidencePayload) closingPayload,
        JSON_QUERY((SELECT CONVERT(nvarchar(max),p.RawPayload) raw FROM capture.Page p WHERE p.RunId=c.RunId ORDER BY p.PageNumber FOR JSON PATH)) pages,
        JSON_QUERY((SELECT CONVERT(nvarchar(128),SUBSTRING(t.RecordKey,1,DATALENGTH(t.RecordKey)-1)) id,t.Sequence ledger,
            CONVERT(nvarchar(max),t.RawPayload) raw FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId
            WHERE m.RunId=c.RunId ORDER BY t.Sequence,t.RecordKey FOR JSON PATH)) records,
        JSON_QUERY((SELECT CONVERT(nvarchar(128),SUBSTRING(t.RecordKey,1,DATALENGTH(t.RecordKey)-1)) recordId,
            CONVERT(nvarchar(128),SUBSTRING(v.ComponentKey,1,DATALENGTH(v.ComponentKey)-1)) component,v.Quantity quantity
            FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId JOIN capture.Movement v ON v.RecordId=t.RecordId
            WHERE m.RunId=c.RunId AND v.AccountKey=c.AccountKey AND v.CurrencyKey=c.CurrencyKey AND v.IssuerKey=c.IssuerKey
            ORDER BY t.RecordKey,v.ComponentKey FOR JSON PATH)) movements
        FROM capture.Reconciliation r JOIN capture.Run c ON c.RunId=r.RunId JOIN capture.Network n ON n.NetworkId=c.NetworkId
        LEFT JOIN capture.BalanceObservation o ON o.ObservationId=r.OpeningId
        LEFT JOIN capture.BalanceObservation z ON z.ObservationId=r.ClosingId
        WHERE r.ReconciliationId=@ReconciliationId AND c.State=1
        AND n.SourceKey=CONVERT(varbinary(256),N'xrpl')+0x01
        AND (o.ObservationId IS NULL OR (o.SourceKey=n.SourceKey AND o.NetworkKey=n.NetworkKey AND o.AccountKey=c.AccountKey AND o.CurrencyKey=c.CurrencyKey AND o.IssuerKey=c.IssuerKey AND o.Sequence=c.FirstSequence-1))
        AND (z.ObservationId IS NULL OR (z.SourceKey=n.SourceKey AND z.NetworkKey=n.NetworkKey AND z.AccountKey=c.AccountKey AND z.CurrencyKey=c.CurrencyKey AND z.IssuerKey=c.IssuerKey AND z.Sequence=c.LastSequence))
        FOR JSON PATH,WITHOUT_ARRAY_WRAPPER) AS Input;
END;
GO
CREATE PROCEDURE binding.PublishCaptureDiagnostic
    @OperationId uniqueidentifier,@VerificationId uniqueidentifier,@Detail nvarchar(max),@Digest varbinary(max),
    @ParentOperationId uniqueidentifier=NULL
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    IF @Detail IS NULL OR ISJSON(@Detail)<>1 OR DATALENGTH(@Detail) NOT BETWEEN 2 AND 2097152
        OR @Digest IS NULL OR DATALENGTH(@Digest)<>32 OR HASHBYTES('SHA2_256',CONVERT(varbinary(max),@Detail))<>@Digest
        THROW 51522,'Invalid bounded capture diagnostic.',1;
    IF ISNULL(JSON_VALUE(@Detail,'$.kind'),'')<>'capture-diagnostic-v2' OR ISNULL(JSON_VALUE(@Detail,'$.version'),'')<>'2'
        OR @ParentOperationId=@OperationId
        OR JSON_QUERY(@Detail,'$.headers') IS NULL OR JSON_QUERY(@Detail,'$.records') IS NULL
        OR JSON_QUERY(@Detail,'$.movements') IS NULL OR JSON_QUERY(@Detail,'$.assets') IS NULL
        OR JSON_QUERY(@Detail,'$.unresolved') IS NULL
        THROW 51522,'Invalid diagnostic contract or lineage.',1;
    IF EXISTS(SELECT [key] COLLATE Latin1_General_100_BIN2 FROM OPENJSON(@Detail) GROUP BY [key] COLLATE Latin1_General_100_BIN2 HAVING COUNT(*)>1)
        OR EXISTS(SELECT 1 FROM OPENJSON(@Detail) WHERE [key] IN ('headers','records','movements','assets','unresolved') AND [type]<>4)
        OR ISNULL(DATALENGTH(JSON_VALUE(@Detail,'$.network')),0)<>100
        OR ISNULL(JSON_VALUE(@Detail,'$.network'),'') NOT LIKE 'testnet-1-session-%'
        OR TRY_CONVERT(binary(16),SUBSTRING(JSON_VALUE(@Detail,'$.network'),19,32),2) IS NULL
        OR ISNULL(DATALENGTH(JSON_VALUE(@Detail,'$.account')),0) NOT BETWEEN 50 AND 70
        OR EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.headers') h WHERE h.[type]<>5 OR EXISTS(
            SELECT 1 FROM OPENJSON(h.value) WHERE [key] IN ('hash','parentHash','transactionRoot') AND (DATALENGTH(value)<>128 OR TRY_CONVERT(binary(32),value,2) IS NULL)))
        OR EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.records') r WHERE r.[type]<>5 OR EXISTS(
            SELECT 1 FROM OPENJSON(r.value) WHERE [key] IN ('id','ledgerHash','transactionSha256','metadataSha256') AND (DATALENGTH(value)<>128 OR TRY_CONVERT(binary(32),value,2) IS NULL)))
        OR EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.movements') m WHERE m.[type]<>5
            OR ISNULL(DATALENGTH(JSON_VALUE(m.value,'$.recordId')),0)<>128
            OR ISNULL(DATALENGTH(JSON_VALUE(m.value,'$.component')),0) NOT BETWEEN 2 AND 256
            OR ISNULL(DATALENGTH(JSON_VALUE(m.value,'$.currency')),0) NOT BETWEEN 2 AND 256
            OR ISNULL(DATALENGTH(JSON_VALUE(m.value,'$.issuer')),0)>256
            OR capture.IsQuantity(JSON_VALUE(m.value,'$.quantity'))<>1)
        OR EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.assets') a WHERE a.[type]<>5
            OR ISNULL(DATALENGTH(JSON_VALUE(a.value,'$.currency')),0) NOT BETWEEN 2 AND 256
            OR ISNULL(DATALENGTH(JSON_VALUE(a.value,'$.issuer')),0)>256
            OR ISNULL(JSON_VALUE(a.value,'$.balance'),'') COLLATE Latin1_General_100_BIN2 NOT IN ('Unknown','Agree','Disagree')
            OR ISNULL(JSON_VALUE(a.value,'$.balanceAnchors'),'') COLLATE Latin1_General_100_BIN2 NOT IN ('Unknown','Matched'))
        THROW 51522,'Invalid diagnostic shape, identities or canonical quantities.',1;
    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @lock int;
        EXEC @lock=sys.sp_getapplock @Resource='AvklareBindingPublication',@LockMode='Exclusive',
            @LockOwner='Transaction',@LockTimeout=30000;
        IF @lock<0 THROW 51521,'Unable to serialize binding publication.',1;

        DECLARE @manifest nvarchar(max),@report nvarchar(max);
        SELECT @manifest=Manifest FROM verification.Publication WHERE OperationId=@VerificationId;
        SELECT @report=CONVERT(nvarchar(max),CONVERT(varchar(max),p.Bytes) COLLATE Latin1_General_100_BIN2_UTF8)
        FROM verification.Payload p JOIN OPENJSON(@manifest,'$.files') WITH(Ordinal int '$.ordinal',Name nvarchar(128) '$.name') f ON f.Ordinal=p.Ordinal
        WHERE p.OperationId=@VerificationId AND f.Name='1/report.json' AND p.Kind='report';
        IF NOT EXISTS(SELECT 1 FROM verification.RetainedHistory(@manifest,@report))
            OR ISNULL(JSON_VALUE(@Detail,'$.account'),'') COLLATE Latin1_General_100_BIN2<>JSON_VALUE(@manifest,'$.accounts[0]') COLLATE Latin1_General_100_BIN2
            OR ISNULL(JSON_VALUE(@Detail,'$.sourceTrust'),'')<>JSON_VALUE(@manifest,'$.trust')
            OR ISNULL(JSON_VALUE(@Detail,'$.historyCompleteness'),'')<>JSON_VALUE(@manifest,'$.coverage')
            OR ISNULL(JSON_VALUE(@Detail,'$.transactionRoots'),'')<>'MatchesRetainedHeaders'
            OR ISNULL(JSON_VALUE(@Detail,'$.balanceCorroboration'),'')<>'Unqualified'
            OR ISNULL(JSON_VALUE(@Detail,'$.first'),'')<>JSON_VALUE(@manifest,'$.first')
            OR ISNULL(JSON_VALUE(@Detail,'$.last'),'')<>JSON_VALUE(@manifest,'$.last')
            OR DATALENGTH(JSON_VALUE(@Detail,'$.account'))<>DATALENGTH(JSON_VALUE(@manifest,'$.accounts[0]'))
            OR JSON_QUERY(@manifest,'$.endpoints[0].result.accounts[0].relevant') IS NULL
            OR JSON_QUERY(@manifest,'$.endpoints[0].result.accounts[0].unresolved') IS NULL
            OR JSON_QUERY(@Detail,'$.headers') IS NULL
            THROW 51522,'Diagnostic needs matching completed retained Testnet history; no eligibility is granted.',1;
        DECLARE @pins TABLE(Ledger bigint PRIMARY KEY,Hash binary(32),ParentHash binary(32),Root binary(32));
        INSERT @pins SELECT Ledger,TRY_CONVERT(binary(32),Hash,2),TRY_CONVERT(binary(32),ParentHash,2),TRY_CONVERT(binary(32),Root,2)
            FROM OPENJSON(@Detail,'$.headers') WITH(Ledger bigint '$.ledger',Hash varchar(64) '$.hash',ParentHash varchar(64) '$.parentHash',Root varchar(64) '$.transactionRoot');
        IF EXISTS(SELECT * FROM @pins EXCEPT SELECT * FROM verification.RetainedHistory(@manifest,@report))
            OR EXISTS(SELECT * FROM verification.RetainedHistory(@manifest,@report) EXCEPT SELECT * FROM @pins)
            THROW 51522,'Diagnostic header chain differs from stored evidence.',1;
        DECLARE @records TABLE(Id nvarchar(64) COLLATE Latin1_General_100_BIN2 PRIMARY KEY,Ledger bigint,Hash varchar(64) COLLATE Latin1_General_100_BIN2,TxIndex bigint,TxDigest varchar(64),MetaDigest varchar(64));
        INSERT @records SELECT * FROM OPENJSON(@Detail,'$.records') WITH(Id nvarchar(64) '$.id',Ledger bigint '$.ledger',Hash varchar(64) '$.ledgerHash',TxIndex bigint '$.transactionIndex',TxDigest varchar(64) '$.transactionSha256',MetaDigest varchar(64) '$.metadataSha256');
        IF (SELECT COUNT(*) FROM @records)>4096 OR EXISTS(SELECT Id,Ledger FROM @records EXCEPT
                SELECT Id,Ledger FROM OPENJSON(@manifest,'$.endpoints[0].result.accounts[0].relevant') WITH(Id nvarchar(64) '$.id',Ledger bigint '$.ledger'))
            OR EXISTS(SELECT Id,Ledger FROM OPENJSON(@manifest,'$.endpoints[0].result.accounts[0].relevant') WITH(Id nvarchar(64) '$.id',Ledger bigint '$.ledger') EXCEPT SELECT Id,Ledger FROM @records)
            OR EXISTS(SELECT 1 FROM @records r LEFT JOIN @pins p ON p.Ledger=r.Ledger AND p.Hash=TRY_CONVERT(binary(32),r.Hash,2)
                WHERE p.Ledger IS NULL OR r.Ledger<TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.first')) OR r.TxIndex NOT BETWEEN 0 AND 4294967295
                    OR r.TxIndex IS NULL OR LEN(r.Id)<>64 OR LEN(r.TxDigest)<>64 OR LEN(r.MetaDigest)<>64)
            THROW 51522,'Authenticated membership differs from the retained publication.',1;
        -- Match binary digests to actual immutable response bytes. C# still owns protocol/root interpretation.
        IF EXISTS(SELECT 1 FROM @records r WHERE NOT EXISTS(
            SELECT 1 FROM verification.Payload p
            CROSS APPLY (VALUES(CONVERT(nvarchar(max),CONVERT(varchar(max),p.Bytes) COLLATE Latin1_General_100_BIN2_UTF8))) raw(Doc)
            CROSS APPLY OPENJSON(CASE WHEN ISJSON(raw.Doc)=1 THEN raw.Doc ELSE N'{}' END,'$.result.ledger.transactions')
                WITH(Id nvarchar(64) '$.hash',Tx nvarchar(max) '$.tx_blob',Meta nvarchar(max) '$.meta_blob') t
            WHERE p.OperationId=@VerificationId AND p.Kind='response' AND t.Id COLLATE Latin1_General_100_BIN2=r.Id
                AND HASHBYTES('SHA2_256',TRY_CONVERT(varbinary(max),t.Tx,2))=TRY_CONVERT(binary(32),r.TxDigest,2)
                AND HASHBYTES('SHA2_256',TRY_CONVERT(varbinary(max),t.Meta,2))=TRY_CONVERT(binary(32),r.MetaDigest,2)))
            THROW 51522,'Authenticated binary digests are not backed by stored responses.',1;
        DECLARE @unknown bit=CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.unresolved')) OR
            EXISTS(SELECT 1 FROM OPENJSON(@manifest,'$.endpoints[0].result.accounts[0].unresolved')) THEN 1 ELSE 0 END;
        DECLARE @assets TABLE(Id uniqueidentifier PRIMARY KEY,RunId uniqueidentifier,OpeningId uniqueidentifier NULL,ClosingId uniqueidentifier NULL,Doc nvarchar(max) COLLATE Latin1_General_100_BIN2);
        IF (SELECT COUNT(*) FROM OPENJSON(@Detail,'$.assets')) NOT BETWEEN 1 AND 16
            THROW 51522,'Invalid diagnostic asset set.',1;
        INSERT @assets SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(a.value,'$.reconciliationId')),c.RunId,r.OpeningId,r.ClosingId,a.value
            FROM OPENJSON(@Detail,'$.assets') a JOIN capture.Reconciliation r ON r.ReconciliationId=TRY_CONVERT(uniqueidentifier,JSON_VALUE(a.value,'$.reconciliationId'))
            JOIN capture.Run c ON c.RunId=r.RunId AND c.State=1 JOIN capture.Network n ON n.NetworkId=c.NetworkId
            WHERE n.SourceKey=CONVERT(varbinary(256),N'xrpl')+0x01 AND n.NetworkKey=CONVERT(varbinary(256),JSON_VALUE(@Detail,'$.network'))+0x01
                AND c.AccountKey=CONVERT(varbinary(256),JSON_VALUE(@Detail,'$.account'))+0x01
                AND c.CurrencyKey=CONVERT(varbinary(256),JSON_VALUE(a.value,'$.currency'))+0x01
                AND c.IssuerKey=COALESCE(CONVERT(varbinary(256),JSON_VALUE(a.value,'$.issuer'))+0x01,0x)
                AND c.FirstSequence=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.first')) AND c.LastSequence=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.last'))
                AND c.RunId=TRY_CONVERT(uniqueidentifier,JSON_VALUE(a.value,'$.runId'));
        IF (SELECT COUNT(*) FROM @assets)<>(SELECT COUNT(*) FROM OPENJSON(@Detail,'$.assets'))
            OR EXISTS(SELECT JSON_VALUE(Doc,'$.currency'),ISNULL(JSON_VALUE(Doc,'$.issuer'),'') FROM @assets GROUP BY JSON_VALUE(Doc,'$.currency'),ISNULL(JSON_VALUE(Doc,'$.issuer'),'') HAVING COUNT(*)>1)
            THROW 51522,'Diagnostic must reference the exact sealed capture and asset set.',1;
        IF EXISTS(SELECT 1 FROM @assets a WHERE NOT EXISTS(
            SELECT 1 FROM capture.Page p CROSS APPLY(VALUES(CONVERT(nvarchar(max),p.RawPayload))) raw(Doc)
            WHERE p.RunId=a.RunId AND ISJSON(raw.Doc)=1 AND JSON_VALUE(raw.Doc,'$.networkId')='1'
                AND CONVERT(varbinary(max),JSON_VALUE(raw.Doc,'$.session'))=CONVERT(varbinary(max),JSON_VALUE(@Detail,'$.network'))
                AND JSON_QUERY(raw.Doc,'$.headers') IS NOT NULL
                AND NOT EXISTS(SELECT * FROM @pins EXCEPT
                    SELECT TRY_CONVERT(bigint,JSON_VALUE(h.value,'$.result.ledger_index')),TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger_hash'),2),
                        TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger.parent_hash'),2),TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger.transaction_hash'),2)
                    FROM OPENJSON(raw.Doc,'$.headers') h)
                AND NOT EXISTS(SELECT TRY_CONVERT(bigint,JSON_VALUE(h.value,'$.result.ledger_index')),TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger_hash'),2),
                        TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger.parent_hash'),2),TRY_CONVERT(binary(32),JSON_VALUE(h.value,'$.result.ledger.transaction_hash'),2)
                    FROM OPENJSON(raw.Doc,'$.headers') h EXCEPT SELECT * FROM @pins)))
            THROW 51522,'Capture transcript does not anchor the retained header chain.',1;
        DECLARE @moves TABLE(Id nvarchar(64) COLLATE Latin1_General_100_BIN2,Currency nvarchar(128) COLLATE Latin1_General_100_BIN2,Issuer nvarchar(128) COLLATE Latin1_General_100_BIN2,Component nvarchar(128) COLLATE Latin1_General_100_BIN2,Quantity nvarchar(386) COLLATE Latin1_General_100_BIN2);
        INSERT @moves SELECT Id,Currency,ISNULL(Issuer,''),Component,Quantity FROM OPENJSON(@Detail,'$.movements') WITH(Id nvarchar(64) '$.recordId',Currency nvarchar(128) '$.currency',Issuer nvarchar(128) '$.issuer',Component nvarchar(128) '$.component',Quantity nvarchar(386) '$.quantity');
        IF EXISTS(SELECT 1 FROM @moves WHERE capture.IsQuantity(Quantity)<>1 OR Quantity='0' OR Id IS NULL OR Currency IS NULL OR Component IS NULL)
            OR EXISTS(SELECT Id,Currency,Issuer,Component FROM @moves GROUP BY Id,Currency,Issuer,Component HAVING COUNT(*)>1)
            THROW 51522,'Invalid exact diagnostic movements.',1;
        DECLARE @id uniqueidentifier,@run uniqueidentifier,@doc nvarchar(max),@membership varchar(16),@movement varchar(16),@allMatched bit=1;
        DECLARE assets CURSOR LOCAL FAST_FORWARD FOR SELECT Id,RunId,Doc FROM @assets;
        OPEN assets; FETCH NEXT FROM assets INTO @id,@run,@doc;
        WHILE @@FETCH_STATUS=0
        BEGIN
            SET @membership=CASE WHEN @unknown=1 THEN 'Unknown' ELSE 'Matched' END;
            IF @unknown=0 AND (EXISTS(SELECT Id,Ledger,Hash,TxIndex FROM @records EXCEPT
                    SELECT CONVERT(nvarchar(64),SUBSTRING(t.RecordKey,1,DATALENGTH(t.RecordKey)-1)),t.Sequence,JSON_VALUE(CONVERT(nvarchar(max),t.RawPayload),'$.ledger_hash'),TRY_CONVERT(bigint,JSON_VALUE(CONVERT(nvarchar(max),t.RawPayload),'$.meta.TransactionIndex')) FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId WHERE m.RunId=@run)
                OR EXISTS(SELECT CONVERT(nvarchar(64),SUBSTRING(t.RecordKey,1,DATALENGTH(t.RecordKey)-1)),t.Sequence FROM capture.Member m JOIN capture.Record t ON t.RecordId=m.RecordId WHERE m.RunId=@run EXCEPT SELECT Id,Ledger FROM @records)) SET @membership='Mismatch';
            SET @movement=CASE WHEN @unknown=1 THEN 'Unknown' ELSE 'Matched' END;
            DECLARE @captured TABLE(Id nvarchar(64) COLLATE Latin1_General_100_BIN2,Component nvarchar(128) COLLATE Latin1_General_100_BIN2,Quantity nvarchar(386) COLLATE Latin1_General_100_BIN2);
            DELETE @captured;
            INSERT @captured SELECT CONVERT(nvarchar(64),SUBSTRING(t.RecordKey,1,DATALENGTH(t.RecordKey)-1)),CONVERT(nvarchar(128),SUBSTRING(v.ComponentKey,1,DATALENGTH(v.ComponentKey)-1)),v.Quantity
                FROM capture.Run c JOIN capture.Member m ON m.RunId=c.RunId JOIN capture.Record t ON t.RecordId=m.RecordId JOIN capture.Movement v ON v.RecordId=t.RecordId AND v.AccountKey=c.AccountKey AND v.CurrencyKey=c.CurrencyKey AND v.IssuerKey=c.IssuerKey WHERE c.RunId=@run;
            IF @unknown=0 AND (EXISTS(SELECT Id,Component,Quantity FROM @moves WHERE Currency=JSON_VALUE(@doc,'$.currency') AND Issuer=ISNULL(JSON_VALUE(@doc,'$.issuer'),'') EXCEPT SELECT * FROM @captured)
                OR EXISTS(SELECT * FROM @captured EXCEPT SELECT Id,Component,Quantity FROM @moves WHERE Currency=JSON_VALUE(@doc,'$.currency') AND Issuer=ISNULL(JSON_VALUE(@doc,'$.issuer'),''))) SET @movement='Mismatch';
            IF ISNULL(JSON_VALUE(@doc,'$.membership'),'')<>@membership OR ISNULL(JSON_VALUE(@doc,'$.movements'),'')<>@movement
                THROW 51522,'Diagnostic comparison differs from persisted membership or movements.',1;
            IF @membership<>'Matched' OR @movement<>'Matched' SET @allMatched=0;
            IF EXISTS(SELECT 1 FROM capture.Reconciliation r JOIN capture.Run c ON c.RunId=r.RunId JOIN capture.Network n ON n.NetworkId=c.NetworkId LEFT JOIN capture.BalanceObservation o ON o.ObservationId=r.OpeningId LEFT JOIN capture.BalanceObservation z ON z.ObservationId=r.ClosingId WHERE r.ReconciliationId=@id AND (
                ISNULL(CONVERT(varchar(36),r.OpeningId),'')<>ISNULL(JSON_VALUE(@doc,'$.opening.observationId'),'') OR ISNULL(CONVERT(varchar(36),r.ClosingId),'')<>ISNULL(JSON_VALUE(@doc,'$.closing.observationId'),'')
                OR (r.OpeningId IS NOT NULL AND (ISNULL(JSON_VALUE(@doc,'$.opening.quantity'),'!')<>o.Quantity OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@doc,'$.opening.ledger')),-1)<>o.Sequence OR ISNULL(JSON_VALUE(@doc,'$.opening.evidenceId'),'')<>CONVERT(nvarchar(128),SUBSTRING(o.EvidenceKey,1,DATALENGTH(o.EvidenceKey)-1))))
                OR (r.ClosingId IS NOT NULL AND (ISNULL(JSON_VALUE(@doc,'$.closing.quantity'),'!')<>z.Quantity OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@doc,'$.closing.ledger')),-1)<>z.Sequence OR ISNULL(JSON_VALUE(@doc,'$.closing.evidenceId'),'')<>CONVERT(nvarchar(128),SUBSTRING(z.EvidenceKey,1,DATALENGTH(z.EvidenceKey)-1))))
                OR (r.OpeningId IS NOT NULL AND (o.SourceKey<>n.SourceKey OR o.NetworkKey<>n.NetworkKey OR o.AccountKey<>c.AccountKey OR o.CurrencyKey<>c.CurrencyKey OR o.IssuerKey<>c.IssuerKey OR o.Sequence<>c.FirstSequence-1 OR o.SourceKey IS NULL))
                OR (r.ClosingId IS NOT NULL AND (z.SourceKey<>n.SourceKey OR z.NetworkKey<>n.NetworkKey OR z.AccountKey<>c.AccountKey OR z.CurrencyKey<>c.CurrencyKey OR z.IssuerKey<>c.IssuerKey OR z.Sequence<>c.LastSequence OR z.SourceKey IS NULL))
                OR (JSON_VALUE(@doc,'$.balance') IN ('Agree','Disagree') AND (r.OpeningId IS NULL OR r.ClosingId IS NULL OR JSON_VALUE(@doc,'$.balanceAnchors')<>'Matched'
                    OR ISNULL(JSON_VALUE(CONVERT(nvarchar(max),r.OpeningEvidencePayload),'$.ledgerHash'),'')<>(SELECT CONVERT(varchar(64),Hash,2) FROM @pins WHERE Ledger=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.first'))-1)
                    OR ISNULL(JSON_VALUE(CONVERT(nvarchar(max),r.ClosingEvidencePayload),'$.ledgerHash'),'')<>(SELECT CONVERT(varchar(64),Hash,2) FROM @pins WHERE Ledger=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.last')))))))
                THROW 51522,'Diagnostic observations or balance anchors differ from persisted evidence.',1;
            FETCH NEXT FROM assets INTO @id,@run,@doc;
        END;
        CLOSE assets; DEALLOCATE assets;
        IF EXISTS(SELECT 1 FROM @moves m WHERE NOT EXISTS(SELECT 1 FROM @assets WHERE JSON_VALUE(Doc,'$.currency')=m.Currency AND ISNULL(JSON_VALUE(Doc,'$.issuer'),'')=m.Issuer))
            OR EXISTS(SELECT 1 FROM @assets a JOIN capture.Run c ON c.RunId=a.RunId JOIN capture.Member m ON m.RunId=c.RunId
                JOIN capture.Movement v ON v.RecordId=m.RecordId AND v.AccountKey=c.AccountKey
                WHERE NOT EXISTS(SELECT 1 FROM @assets included WHERE v.CurrencyKey=CONVERT(varbinary(256),JSON_VALUE(included.Doc,'$.currency'))+0x01
                    AND v.IssuerKey=COALESCE(CONVERT(varbinary(256),JSON_VALUE(included.Doc,'$.issuer'))+0x01,0x))) SET @allMatched=0;
        DECLARE @binding varchar(16)=CASE WHEN @unknown=1 THEN 'Unknown' WHEN @allMatched=1 THEN 'Matched' ELSE 'Mismatch' END;
        IF ISNULL(JSON_VALUE(@Detail,'$.financialBinding'),'')<>@binding THROW 51522,'Invalid aggregate financial binding.',1;
        IF @ParentOperationId IS NOT NULL
        BEGIN
            DECLARE @parent nvarchar(max)=(SELECT Evidence FROM binding.Assessment WHERE OperationId=@ParentOperationId AND Eligible=0);
            IF ISNULL(JSON_VALUE(@parent,'$.kind'),'')<>'capture-diagnostic-v2'
                OR CONVERT(varbinary(max),JSON_QUERY(@parent,'$.headers'))<>CONVERT(varbinary(max),JSON_QUERY(@Detail,'$.headers'))
                OR CONVERT(varbinary(max),JSON_QUERY(@parent,'$.records'))<>CONVERT(varbinary(max),JSON_QUERY(@Detail,'$.records'))
                OR ISNULL(JSON_VALUE(@parent,'$.network'),'') COLLATE Latin1_General_100_BIN2<>JSON_VALUE(@Detail,'$.network') COLLATE Latin1_General_100_BIN2
                OR ISNULL(JSON_VALUE(@parent,'$.account'),'') COLLATE Latin1_General_100_BIN2<>JSON_VALUE(@Detail,'$.account') COLLATE Latin1_General_100_BIN2
                OR EXISTS(SELECT ReconciliationId,RunId FROM binding.DiagnosticCapture WHERE OperationId=@ParentOperationId EXCEPT SELECT Id,RunId FROM @assets)
                OR EXISTS(SELECT Id,RunId FROM @assets EXCEPT SELECT ReconciliationId,RunId FROM binding.DiagnosticCapture WHERE OperationId=@ParentOperationId)
                THROW 51508,'Diagnostic parent does not establish the same capture and authenticated history.',1;
        END;
        IF EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId)
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId AND VerificationId=@VerificationId AND Eligible=0 AND Digest=@Digest AND CONVERT(varbinary(max),Evidence)=CONVERT(varbinary(max),@Detail))
                OR (@ParentOperationId IS NULL AND EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId))
                OR (@ParentOperationId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId AND ParentOperationId=@ParentOperationId))
                THROW 51502,'Conflicting diagnostic retry or retrospective parenting.',1;
        END
        ELSE
        BEGIN
            INSERT binding.Assessment(OperationId,VerificationId,Eligible,Reason,Evidence,Digest) VALUES(@OperationId,@VerificationId,0,'OperationalCorroborationUnavailable',@Detail,@Digest);
            INSERT binding.DiagnosticCapture SELECT @OperationId,Id,RunId,OpeningId,ClosingId FROM @assets;
            IF @ParentOperationId IS NOT NULL INSERT binding.Lineage VALUES(@OperationId,@ParentOperationId);
        END;
        COMMIT;
        SELECT OperationId,Eligible,Reason FROM binding.Assessment WHERE OperationId=@OperationId;
    END TRY
    BEGIN CATCH
        IF CURSOR_STATUS('local','assets')>=0 CLOSE assets;
        IF CURSOR_STATUS('local','assets')>=-1 DEALLOCATE assets;
        IF XACT_STATE()<>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
GRANT EXECUTE ON binding.ReadCapture TO AvklareBindingRuntime;
GRANT EXECUTE ON binding.PublishCaptureDiagnostic TO AvklareBindingRuntime;
DENY INSERT,UPDATE,DELETE ON binding.DiagnosticCapture TO AvklareBindingRuntime,AvklareCaptureRuntime,AvklareVerificationRuntime,AvklareStatementRuntime;
