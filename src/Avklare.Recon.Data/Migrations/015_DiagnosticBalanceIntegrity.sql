-- Additive balance-integrity correction. Historical scripts and assessment bytes remain unchanged.
ALTER PROCEDURE binding.ReadCapture @ReconciliationId uniqueidentifier AS
BEGIN
    SET NOCOUNT ON;
    SELECT (SELECT r.ReconciliationId,c.RunId,
        CONVERT(nvarchar(128),SUBSTRING(n.SourceKey,1,DATALENGTH(n.SourceKey)-1)) source,
        CONVERT(nvarchar(128),SUBSTRING(n.NetworkKey,1,DATALENGTH(n.NetworkKey)-1)) network,
        CONVERT(nvarchar(128),SUBSTRING(c.AccountKey,1,DATALENGTH(c.AccountKey)-1)) account,
        CONVERT(nvarchar(128),SUBSTRING(c.CurrencyKey,1,DATALENGTH(c.CurrencyKey)-1)) currency,
        CASE WHEN DATALENGTH(c.IssuerKey)>0 THEN CONVERT(nvarchar(128),SUBSTRING(c.IssuerKey,1,DATALENGTH(c.IssuerKey)-1)) END issuer,
        c.FirstSequence first,c.LastSequence last,c.State state,
        JSON_QUERY((SELECT CASE r.BalanceStatus WHEN 0 THEN 'Unknown' WHEN 1 THEN 'Agree' WHEN 2 THEN 'Disagree' END status,
            r.BalanceReasons reasons,r.MovementTotal movementTotal,r.CalculatedClosing calculatedClosing,r.Difference difference
            FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)) reconciliationBalance,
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
ALTER PROCEDURE binding.Publish
    @OperationId uniqueidentifier,@VerificationId uniqueidentifier,@Proof nvarchar(max),@Detail nvarchar(max),@Digest varbinary(max)
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    IF @Proof IS NULL AND JSON_VALUE(@Detail,'$.kind') IN ('capture-diagnostic-v2','capture-diagnostic-v3')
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
ALTER PROCEDURE binding.PublishCaptureDiagnostic
    @OperationId uniqueidentifier,@VerificationId uniqueidentifier,@Detail nvarchar(max),@Digest varbinary(max),
    @ParentOperationId uniqueidentifier=NULL
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    IF @Detail IS NULL OR ISJSON(@Detail)<>1 OR DATALENGTH(@Detail) NOT BETWEEN 2 AND 2097152
        OR @Digest IS NULL OR DATALENGTH(@Digest)<>32 OR HASHBYTES('SHA2_256',CONVERT(varbinary(max),@Detail))<>@Digest
        THROW 51522,'Invalid bounded capture diagnostic.',1;
    IF @OperationId IS NULL OR @OperationId='00000000-0000-0000-0000-000000000000'
        OR @VerificationId IS NULL OR @VerificationId='00000000-0000-0000-0000-000000000000'
        OR @ParentOperationId=@OperationId THROW 51522,'Invalid diagnostic operation or parent.',1;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @lock int;
        EXEC @lock=sys.sp_getapplock @Resource='AvklareBindingPublication',@LockMode='Exclusive',
            @LockOwner='Transaction',@LockTimeout=30000;
        IF @lock<0 THROW 51521,'Unable to serialize binding publication.',1;

        -- A historical exact retry returns original immutable bytes, not a newly validated assessment.
        IF EXISTS(SELECT 1 FROM binding.Assessment WHERE OperationId=@OperationId)
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM binding.Assessment a WHERE a.OperationId=@OperationId
                AND a.VerificationId=@VerificationId AND a.Eligible=0 AND a.Reason='OperationalCorroborationUnavailable'
                AND a.Digest=@Digest AND DATALENGTH(a.Evidence)=DATALENGTH(@Detail)
                AND CONVERT(varbinary(max),a.Evidence)=CONVERT(varbinary(max),@Detail)
                AND JSON_VALUE(a.Evidence,'$.kind') IN ('capture-diagnostic-v2','capture-diagnostic-v3')
                AND EXISTS(SELECT 1 FROM binding.DiagnosticCapture d WHERE d.OperationId=a.OperationId))
                OR (@ParentOperationId IS NULL AND EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId))
                OR (@ParentOperationId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM binding.Lineage WHERE OperationId=@OperationId AND ParentOperationId=@ParentOperationId))
                THROW 51502,'Conflicting diagnostic retry or retrospective parenting.',1;
            COMMIT;
            SELECT OperationId,Eligible,Reason FROM binding.Assessment WHERE OperationId=@OperationId;
            RETURN;
        END;
        IF ISNULL(JSON_VALUE(@Detail,'$.kind'),'') COLLATE Latin1_General_100_BIN2<>'capture-diagnostic-v3'
            OR ISNULL(JSON_VALUE(@Detail,'$.version'),'')<>'3'
            THROW 51522,'New capture diagnostics require the balance-integrity v3 contract.',1;

        DECLARE @fields TABLE(Shape varchar(16),Name nvarchar(64) COLLATE Latin1_General_100_BIN2,JsonType int,Nullable bit);
        INSERT @fields VALUES
            ('top','version',2,0),
            ('top','kind',1,0),
            ('top','network',1,0),
            ('top','account',1,0),
            ('top','first',2,0),
            ('top','last',2,0),
            ('top','headers',4,0),
            ('top','records',4,0),
            ('top','movements',4,0),
            ('top','assets',4,0),
            ('top','financialBinding',1,0),
            ('top','historyCompleteness',1,0),
            ('top','sourceTrust',1,0),
            ('top','transactionRoots',1,0),
            ('top','balanceCorroboration',1,0),
            ('top','unresolved',4,0),
            ('top','decoderSha256',1,0),
            ('top','model',1,0),
            ('top','dependencyLock',1,0),
            ('asset','reconciliationId',1,0),
            ('asset','runId',1,0),
            ('asset','currency',1,0),
            ('asset','issuer',1,1),
            ('asset','opening',5,1),
            ('asset','closing',5,1),
            ('asset','membership',1,0),
            ('asset','movements',1,0),
            ('asset','balance',1,0),
            ('asset','balanceAnchors',1,0),
            ('asset','movementTotal',1,0),
            ('asset','calculatedClosing',1,1),
            ('asset','difference',1,1),
            ('asset','openingUsable',3,0),
            ('asset','closingUsable',3,0),
            ('asset','balanceEvidence',1,0),
            ('asset','balanceReasons',2,0),
            ('observation','observationId',1,0),
            ('observation','ledger',2,0),
            ('observation','quantity',1,0),
            ('observation','evidenceId',1,0),
            ('header','ledger',2,0),
            ('header','hash',1,0),
            ('header','parentHash',1,0),
            ('header','transactionRoot',1,0),
            ('record','id',1,0),
            ('record','ledger',2,0),
            ('record','ledgerHash',1,0),
            ('record','transactionIndex',2,0),
            ('record','transactionSha256',1,0),
            ('record','metadataSha256',1,0),
            ('movement','recordId',1,0),
            ('movement','currency',1,0),
            ('movement','issuer',1,1),
            ('movement','component',1,0),
            ('movement','quantity',1,0);
        DECLARE @docs TABLE(Id int IDENTITY PRIMARY KEY,Shape varchar(16),Doc nvarchar(max));
        INSERT @docs VALUES('top',@Detail);
        IF EXISTS(SELECT 1 FROM OPENJSON(@Detail) j LEFT JOIN @fields f ON f.Shape='top' AND f.Name=j.[key] COLLATE Latin1_General_100_BIN2 AND DATALENGTH(f.Name)=DATALENGTH(j.[key])
            WHERE f.Name IS NULL OR (j.[type]<>f.JsonType AND NOT(j.[type]=0 AND f.Nullable=1)))
            OR EXISTS(SELECT 1 FROM @fields f WHERE f.Shape='top' AND NOT EXISTS(SELECT 1 FROM OPENJSON(@Detail) j WHERE j.[key] COLLATE Latin1_General_100_BIN2=f.Name AND DATALENGTH(j.[key])=DATALENGTH(f.Name)))
            THROW 51522,'Invalid diagnostic JSON object, fields or types.',1;
        IF EXISTS(SELECT 1 FROM (VALUES('$.assets'),('$.records'),('$.headers'),('$.movements')) p(Path)
            CROSS APPLY OPENJSON(@Detail,p.Path) j WHERE j.[type]<>5)
            OR EXISTS(SELECT 1 FROM OPENJSON(@Detail,'$.unresolved') WHERE [type]<>1)
            THROW 51522,'Diagnostic arrays contain an invalid JSON type.',1;
        INSERT @docs SELECT 'asset',value FROM OPENJSON(@Detail,'$.assets');
        INSERT @docs SELECT 'record',value FROM OPENJSON(@Detail,'$.records');
        INSERT @docs SELECT 'header',value FROM OPENJSON(@Detail,'$.headers');
        INSERT @docs SELECT 'movement',value FROM OPENJSON(@Detail,'$.movements');
        INSERT @docs SELECT 'observation',JSON_QUERY(a.value,p.Path) FROM OPENJSON(@Detail,'$.assets') a
            CROSS JOIN (VALUES('$.opening'),('$.closing')) p(Path) WHERE JSON_QUERY(a.value,p.Path) IS NOT NULL;
        IF EXISTS(SELECT d.Id,j.[key] COLLATE Latin1_General_100_BIN2 FROM @docs d CROSS APPLY OPENJSON(d.Doc) j
                GROUP BY d.Id,j.[key] COLLATE Latin1_General_100_BIN2 HAVING COUNT(*)>1)
            OR EXISTS(SELECT 1 FROM @docs d CROSS APPLY OPENJSON(d.Doc) j LEFT JOIN @fields f
                ON f.Shape=d.Shape AND f.Name=j.[key] COLLATE Latin1_General_100_BIN2 AND DATALENGTH(f.Name)=DATALENGTH(j.[key])
                WHERE f.Name IS NULL OR (j.[type]<>f.JsonType AND NOT(j.[type]=0 AND f.Nullable=1)))
            OR EXISTS(SELECT 1 FROM @docs d JOIN @fields f ON f.Shape=d.Shape
                WHERE NOT EXISTS(SELECT 1 FROM OPENJSON(d.Doc) j WHERE j.[key] COLLATE Latin1_General_100_BIN2=f.Name AND DATALENGTH(j.[key])=DATALENGTH(f.Name)))
            THROW 51522,'Duplicate, missing, unknown or incorrectly typed diagnostic fields.',1;
        IF EXISTS(SELECT 1 FROM @docs d CROSS APPLY OPENJSON(d.Doc) j
            WHERE j.[key] COLLATE Latin1_General_100_BIN2 IN ('quantity','movementTotal','calculatedClosing','difference')
                AND j.[type]<>0 AND capture.IsQuantity(j.value)<>1)
            OR EXISTS(SELECT 1 FROM @docs d CROSS APPLY OPENJSON(d.Doc) j WHERE j.[type]=2 AND
                (TRY_CONVERT(bigint,j.value) IS NULL OR CONVERT(varbinary(max),CONVERT(nvarchar(40),TRY_CONVERT(bigint,j.value)))<>CONVERT(varbinary(max),j.value)))
            THROW 51522,'Diagnostic quantities or integer fields are not canonical.',1;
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

            -- SQL checks identity and exact persisted values; C# remains the only arithmetic implementation.
            DECLARE @openingUsable bit=CASE JSON_VALUE(@doc,'$.openingUsable') WHEN 'true' THEN 1 ELSE 0 END,
                @closingUsable bit=CASE JSON_VALUE(@doc,'$.closingUsable') WHEN 'true' THEN 1 ELSE 0 END;
            DECLARE @expectedBalance varchar(16),@expectedReasons int,@expectedTotal varchar(386),
                @expectedClosing varchar(386),@expectedDifference varchar(386),@storedStatus tinyint,
                @openingPayload nvarchar(max),@closingPayload nvarchar(max),@openingId uniqueidentifier,@closingId uniqueidentifier;
            SELECT @storedStatus=r.BalanceStatus,
                @expectedBalance=CASE WHEN @openingUsable=1 AND @closingUsable=1 THEN
                    CASE r.BalanceStatus WHEN 1 THEN 'Agree' WHEN 2 THEN 'Disagree' ELSE 'Unknown' END ELSE 'Unknown' END,
                @expectedReasons=CASE WHEN @openingUsable=1 AND @closingUsable=1 THEN r.BalanceReasons ELSE
                    CASE WHEN @openingUsable=0 THEN 1 ELSE 0 END+CASE WHEN @closingUsable=0 THEN 2 ELSE 0 END END,
                @expectedTotal=r.MovementTotal,@expectedClosing=CASE WHEN @openingUsable=1 THEN r.CalculatedClosing END,
                @expectedDifference=CASE WHEN @openingUsable=1 AND @closingUsable=1 THEN r.Difference END,
                @openingPayload=CONVERT(nvarchar(max),r.OpeningEvidencePayload),@closingPayload=CONVERT(nvarchar(max),r.ClosingEvidencePayload),
                @openingId=r.OpeningId,@closingId=r.ClosingId FROM capture.Reconciliation r WHERE r.ReconciliationId=@id;
            IF CONVERT(varbinary(max),JSON_VALUE(@doc,'$.balance'))<>CONVERT(varbinary(max),CONVERT(nvarchar(16),@expectedBalance))
                OR TRY_CONVERT(int,JSON_VALUE(@doc,'$.balanceReasons'))<>@expectedReasons
                OR CONVERT(varbinary(max),JSON_VALUE(@doc,'$.balanceEvidence'))<>CONVERT(varbinary(max),CONVERT(nvarchar(16),
                    CASE WHEN @openingUsable=1 AND @closingUsable=1 THEN 'Full' WHEN @openingUsable=1 OR @closingUsable=1 THEN 'Partial' ELSE 'Unavailable' END))
                OR CONVERT(varbinary(max),JSON_VALUE(@doc,'$.balanceAnchors'))<>CONVERT(varbinary(max),CONVERT(nvarchar(16),
                    CASE WHEN @openingUsable=1 AND @closingUsable=1 THEN 'Matched' ELSE 'Unknown' END))
                OR EXISTS(SELECT CONVERT(varbinary(max),JSON_VALUE(@doc,'$.movementTotal')),
                            CONVERT(varbinary(max),JSON_VALUE(@doc,'$.calculatedClosing')),CONVERT(varbinary(max),JSON_VALUE(@doc,'$.difference'))
                    EXCEPT SELECT CONVERT(varbinary(max),CONVERT(nvarchar(386),@expectedTotal)),
                        CONVERT(varbinary(max),CONVERT(nvarchar(386),@expectedClosing)),CONVERT(varbinary(max),CONVERT(nvarchar(386),@expectedDifference)))
                OR (@openingUsable=1 AND (@openingId IS NULL OR @expectedClosing IS NULL))
                OR (@openingUsable=1 AND @closingUsable=1 AND (@storedStatus NOT IN (1,2) OR @expectedDifference IS NULL
                    OR (@storedStatus=1 AND (@expectedReasons<>0 OR @expectedDifference<>'0'))
                    OR (@storedStatus=2 AND (@expectedReasons<>4 OR @expectedDifference='0'))))
                THROW 51522,'Diagnostic balance outcome or exact quantities differ from persisted reconciliation.',1;
            IF (@openingUsable=1 AND (@openingId IS NULL OR @openingPayload IS NULL
                    OR ISNULL(JSON_VALUE(@openingPayload,'$.ledgerHash'),'') COLLATE Latin1_General_100_BIN2<>(SELECT CONVERT(varchar(64),Hash,2) FROM @pins WHERE Ledger=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.first'))-1)
                    OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@openingPayload,'$.ledger')),-1)<>TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.first'))-1
                    OR ISNULL(JSON_VALUE(@openingPayload,'$.status'),'') COLLATE Latin1_General_100_BIN2 NOT IN ('Observed','AccountAbsent','TrustLineAbsent')
                    OR NOT EXISTS(SELECT 1 FROM OPENJSON(@openingPayload,'$.responses') WHERE [type]=1)))
                OR (@closingUsable=1 AND (@closingId IS NULL OR @closingPayload IS NULL
                    OR ISNULL(JSON_VALUE(@closingPayload,'$.ledgerHash'),'') COLLATE Latin1_General_100_BIN2<>(SELECT CONVERT(varchar(64),Hash,2) FROM @pins WHERE Ledger=TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.last')))
                    OR ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@closingPayload,'$.ledger')),-1)<>TRY_CONVERT(bigint,JSON_VALUE(@Detail,'$.last'))
                    OR ISNULL(JSON_VALUE(@closingPayload,'$.status'),'') COLLATE Latin1_General_100_BIN2 NOT IN ('Observed','AccountAbsent','TrustLineAbsent')
                    OR NOT EXISTS(SELECT 1 FROM OPENJSON(@closingPayload,'$.responses') WHERE [type]=1)))
                THROW 51522,'Usable balance evidence requires its actual observation and retained boundary response.',1;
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
            IF ISNULL(JSON_VALUE(@parent,'$.kind'),'') NOT IN ('capture-diagnostic-v2','capture-diagnostic-v3')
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
