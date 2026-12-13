SET NOCOUNT ON;
IF SESSION_CONTEXT(N'AvklareDeploymentServer') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentDatabase') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentPrincipal') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentStream') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentOperation') IS NULL
 OR CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentServer'))
 OR DB_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentDatabase'))
 OR USER_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentPrincipal'))
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentStream'))<>N'avklare-curated-v1'
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentOperation'))<>N'Upgrade'
 THROW 51800,'Unexpected opening observation deployment authorization.',1;
GO
ALTER PROCEDURE opening.Work
 @Action varchar(12),@Worker uniqueidentifier,@JobId uniqueidentifier=NULL,@Fence bigint=NULL,
 @Probe nvarchar(96)=NULL,@Request varbinary(max)=NULL,@Attempt bigint=NULL,@Response varbinary(max)=NULL,@Failure varchar(32)=NULL,@Result nvarchar(max)=NULL AS
BEGIN
 SET NOCOUNT ON; SET XACT_ABORT ON;
 BEGIN TRY
  BEGIN TRANSACTION;
  DECLARE @lock int,@now datetime2=SYSUTCDATETIME();
  EXEC @lock=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @lock<0 THROW 51901,'Opening authorization unavailable.',1;
  EXEC @lock=sys.sp_getapplock @Resource='AvklareOpeningBudget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @lock<0 THROW 51901,'Opening budget unavailable.',1;
  IF @Worker IS NULL OR @Worker=CONVERT(uniqueidentifier,0x0) THROW 51902,'Invalid worker.',1;
  IF @Action='Claim' SELECT TOP(1) @JobId=JobId FROM opening.Job WITH(UPDLOCK,HOLDLOCK)
   WHERE State='Queued' OR State='Running' AND LeaseUtc<=@now ORDER BY CreatedUtc,JobId;
  IF @JobId IS NULL BEGIN COMMIT; RETURN; END;
  DECLARE @owner nvarchar(64),@stamp nvarchar(256),@resource nvarchar(255),@valid bit=0,@expired bit=0;
  SELECT @owner=OwnerId,@stamp=SessionStamp FROM opening.Job WHERE JobId=@JobId;
  SET @resource=N'AvklarePortfolio:'+@owner;
  EXEC @lock=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @lock<0 THROW 51901,'Opening owner unavailable.',1;
  SELECT @valid=1 FROM opening.Job j JOIN portfolio.Wallet w ON w.WalletId=j.WalletId JOIN [identity].AspNetUsers u ON u.Id=j.OwnerId
   JOIN [identity].AspNetUserRoles ur ON ur.UserId=u.Id JOIN [identity].AspNetRoles r ON r.Id=ur.RoleId JOIN opening.Policy p ON p.Id=1
   WHERE j.JobId=@JobId AND w.OwnerId=j.OwnerId AND w.Version=j.OriginalVersion AND w.OpeningDate=j.OpeningDate AND w.State='Pending'
    AND u.IsActive=1 AND u.SecurityStamp COLLATE Latin1_General_100_BIN2=j.SessionStamp AND r.Name IN('Administrator','Accountant') AND j.Generation=p.Generation;
  IF @Action='Claim' BEGIN
   IF EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND (State='Terminal' OR State='Running' AND LeaseUtc>@now)) THROW 51906,'Lease unavailable.',1;
   IF @valid=0 OR EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND (DeadlineUtc<=@now OR Claims>=3)) BEGIN
    UPDATE opening.Job SET State='Terminal',Worker=NULL,LeaseUtc=NULL WHERE JobId=@JobId;
    INSERT opening.Terminal VALUES(@JobId,'StaleOrExpired',NULL,NULL,0,@now);
   END ELSE BEGIN
    UPDATE opening.Job SET State='Running',Worker=@Worker,Fence=Fence+1,Claims=Claims+1,LeaseUtc=DATEADD(second,15,@now),DeadlineUtc=COALESCE(DeadlineUtc,DATEADD(second,120,@now)) WHERE JobId=@JobId;
    SELECT j.JobId,j.WalletId,j.OriginalVersion,CONVERT(datetime2,j.OpeningDate) OpeningDate,j.Address,j.Generation,j.SessionId,j.State,j.Fence,CONVERT(nvarchar(max),NULL) Result,j.CreatedUtc,j.DeadlineUtc FROM opening.Job j WHERE j.JobId=@JobId;
   END;
   COMMIT; RETURN;
  END;
  IF NOT EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND State='Running' AND Worker=@Worker AND Fence=@Fence AND LeaseUtc>@now)
   THROW 51906,'Stale worker fence.',1;
  IF @Action='Dispatch' BEGIN
   IF @valid=0 OR EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND DeadlineUtc<=@now) THROW 51904,'Opening authority or deadline expired.',1;
   IF @Request IS NULL OR DATALENGTH(@Request) NOT BETWEEN 1 AND 8192 OR @Probe IS NULL OR DATALENGTH(@Probe)>192 THROW 51902,'Invalid dispatch.',1;
   -- Probe identities are ASCII protocol tokens, independent of database collation and code-page conversion.
   DECLARE @probePosition int=1,@probeCode int;
   WHILE @probePosition<=DATALENGTH(@Probe)/2
   BEGIN
    SET @probeCode=UNICODE(SUBSTRING(@Probe,@probePosition,1));
    IF NOT (@probeCode BETWEEN 97 AND 122 OR @probeCode BETWEEN 48 AND 57 OR @probeCode IN(58,95))
     THROW 51902,'Invalid canonical probe identity.',1;
    SET @probePosition+=1;
   END;
   DECLARE @requestJson nvarchar(max)=CONVERT(nvarchar(max),CONVERT(varchar(max),@Request) COLLATE Latin1_General_100_BIN2_UTF8),@method nvarchar(32);
   IF ISJSON(@requestJson)<>1 THROW 51902,'Invalid offline read request.',1;
   SET @method=JSON_VALUE(@requestJson,'$.method');
   DECLARE @indexText nvarchar(96)=SUBSTRING(@Probe,CHARINDEX(':',@Probe)+1,96),
    @requestIndex nvarchar(4000)=JSON_VALUE(@requestJson,'$.params[0].ledger_index'),
    @requestLedgerHash nvarchar(4000)=JSON_VALUE(@requestJson,'$.params[0].ledger_hash'),
    @requestHash binary(32)=HASHBYTES('SHA2_256',@Request);
   IF @method IS NULL OR NOT ((@Probe IN('identity','identity_final') AND @method COLLATE Latin1_General_100_BIN2='server_info') OR
    (@Probe='account_info' AND @method COLLATE Latin1_General_100_BIN2='account_info') OR
    ((@Probe LIKE 'header:%' OR @Probe LIKE 'recheck:%') AND @method COLLATE Latin1_General_100_BIN2='ledger' AND
     TRY_CONVERT(bigint,@indexText) BETWEEN 1 AND 4294967295 AND @indexText=CONVERT(varchar(20),TRY_CONVERT(bigint,@indexText)) AND
     ((@Probe LIKE 'header:%' AND ISNULL(@requestIndex,'')=@indexText AND @requestLedgerHash IS NULL) OR
      (@Probe LIKE 'recheck:%' AND @requestIndex IS NULL AND ISNULL(DATALENGTH(@requestLedgerHash),0)=128 AND
       @requestLedgerHash COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9A-F]%'))) OR
    (@Probe LIKE 'lines:%' AND @method COLLATE Latin1_General_100_BIN2='account_lines' AND TRY_CONVERT(int,@indexText) BETWEEN 0 AND 15 AND
     @indexText=CONVERT(varchar(20),TRY_CONVERT(int,@indexText)))) THROW 51902,'Unsupported read dispatch.',1;
   IF EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND RecordedUtc IS NULL AND Fence=@Fence) THROW 51906,'An exchange is already in flight.',1;
   IF @Probe LIKE 'recheck:%' AND NOT EXISTS(SELECT 1 FROM opening.Exchange x JOIN opening.Evidence e ON e.Hash=x.ResponseHash
    CROSS APPLY(VALUES(CONVERT(nvarchar(max),CONVERT(varchar(max),e.Payload) COLLATE Latin1_General_100_BIN2_UTF8))) decoded(Json)
    WHERE x.JobId=@JobId AND x.Fence=@Fence AND x.Probe=CONCAT('header:',@indexText)
     AND JSON_VALUE(CASE WHEN ISJSON(decoded.Json)=1 THEN decoded.Json END,'$.result.ledger_hash') COLLATE Latin1_General_100_BIN2=@requestLedgerHash)
    THROW 51902,'Boundary recheck requires current-fence discovery.',1;
   IF EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND (Attempts>=96 OR ChargedBytes>14680064)) OR
    (SELECT COUNT(*) FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe)>=2 OR
    EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe AND
      (RequestHash<>@requestHash OR (Fence=@Fence AND ResponseHash IS NOT NULL))) OR
    (@Probe LIKE 'header:%' AND NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe) AND
     (SELECT COUNT(DISTINCT Probe) FROM opening.Exchange WHERE JobId=@JobId AND Probe LIKE 'header:%')>=32) OR
    (@Probe LIKE 'recheck:%' AND NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe) AND
     (SELECT COUNT(DISTINCT Probe) FROM opening.Exchange WHERE JobId=@JobId AND Probe LIKE 'recheck:%')>=2)
    THROW 51905,'Opening exchange budget exhausted.',1;
   IF NOT EXISTS(SELECT 1 FROM opening.Evidence WHERE Hash=@requestHash) INSERT opening.Evidence VALUES(@requestHash,@Request);
   UPDATE opening.Job SET Attempts=Attempts+1,ChargedBytes=ChargedBytes+2097152,LeaseUtc=DATEADD(second,15,@now) WHERE JobId=@JobId;
   SELECT @Attempt=Attempts FROM opening.Job WHERE JobId=@JobId;
   INSERT opening.Exchange VALUES(@JobId,@Attempt,@Fence,@Probe,@requestHash,NULL,NULL,@now,NULL);
   SELECT @Attempt;
  END ELSE IF @Action='Record' BEGIN
   IF (@Response IS NULL AND (@Failure IS NULL OR @Failure NOT IN('TransportFailure','CancelledOrTimeout'))) OR (@Response IS NOT NULL AND (@Failure IS NOT NULL OR DATALENGTH(@Response) NOT BETWEEN 1 AND 2097152))
    THROW 51902,'Invalid exchange result.',1;
   IF NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Attempt=@Attempt AND Fence=@Fence AND RecordedUtc IS NULL) THROW 51906,'Exchange already recorded or fenced.',1;
   DECLARE @responseHash binary(32)=HASHBYTES('SHA2_256',@Response);
   IF @Response IS NOT NULL AND NOT EXISTS(SELECT 1 FROM opening.Evidence WHERE Hash=@responseHash) INSERT opening.Evidence VALUES(@responseHash,@Response);
   UPDATE opening.Exchange SET ResponseHash=@responseHash,Failure=@Failure,RecordedUtc=@now WHERE JobId=@JobId AND Attempt=@Attempt;
   IF @Response IS NOT NULL UPDATE opening.Job SET ChargedBytes=ChargedBytes-2097152+DATALENGTH(@Response) WHERE JobId=@JobId;
  END ELSE IF @Action='Publish' BEGIN
   IF @Result IS NULL OR ISJSON(@Result,OBJECT)<>1 OR DATALENGTH(@Result)>32768 THROW 51902,'Invalid opening publication.',1;
   DECLARE @resultFields TABLE(Name nvarchar(4000) COLLATE Latin1_General_100_BIN2,Value nvarchar(max) COLLATE Latin1_General_100_BIN2,Kind int);
   INSERT @resultFields SELECT [key],value,type FROM OPENJSON(@Result);
   -- Appending a sentinel makes comparisons sensitive to trailing spaces in JSON names and string enums.
   IF (SELECT COUNT(*) FROM @resultFields)<>18 OR EXISTS(
    SELECT 1 FROM (VALUES ('Outcome',1,1),('Complete',3,3),('Generation',1,1),('SessionId',1,1),('Endpoint',1,1),
     ('ReaderVersion',1,1),('PolicyVersion',1,1),('Trust',1,1),('Lifecycle',1,1),('Predecessor',0,2),('PredecessorHash',0,1),
     ('FirstIncluded',0,2),('FirstIncludedHash',0,1),('Assets',4,4),('TrustLineOutcome',1,1),('Scope',1,1),
     ('StateAuthentication',1,1),('HistoryCompleteness',1,1)) expected(Name,Kind1,Kind2)
    WHERE (SELECT COUNT(*) FROM @resultFields f WHERE f.Name+N'!'=expected.Name+N'!' AND f.Kind IN(expected.Kind1,expected.Kind2))<>1)
    THROW 51902,'Invalid opening result structure.',1;
   DECLARE @outcome nvarchar(max),@complete bit,@generation nvarchar(max),@session nvarchar(max),@endpoint nvarchar(max),
    @pText nvarchar(max),@fText nvarchar(max),@pHash nvarchar(max),@fHash nvarchar(max),@address varchar(35),
    @p bigint,@f bigint,@assetJson nvarchar(max),@lineOutcome nvarchar(max),@openingDate date;
   SELECT @outcome=JSON_VALUE(@Result,'$.Outcome'),@complete=CASE JSON_VALUE(@Result,'$.Complete') WHEN 'true' THEN 1 ELSE 0 END,
    @generation=JSON_VALUE(@Result,'$.Generation'),@session=JSON_VALUE(@Result,'$.SessionId'),@endpoint=JSON_VALUE(@Result,'$.Endpoint'),
    @pText=JSON_VALUE(@Result,'$.Predecessor'),@fText=JSON_VALUE(@Result,'$.FirstIncluded'),
    @pHash=JSON_VALUE(@Result,'$.PredecessorHash'),@fHash=JSON_VALUE(@Result,'$.FirstIncludedHash'),
    @assetJson=JSON_QUERY(@Result,'$.Assets'),@lineOutcome=JSON_VALUE(@Result,'$.TrustLineOutcome');
   SELECT @p=TRY_CONVERT(bigint,@pText),@f=TRY_CONVERT(bigint,@fText);
   SELECT @address=Address,@openingDate=OpeningDate FROM opening.Job WHERE JobId=@JobId;
   IF @outcome IS NULL OR @outcome COLLATE Latin1_General_100_BIN2+N'!' NOT IN
    ('Complete!','HistoricalStateUnavailable!','AccountAbsent!','GenerationOrSessionChanged!','UnsupportedInterpretation!','UnsupportedAssetLimit!','IncompletePagination!','Unavailable!','CancelledOrTimeout!') OR
    @complete<>CASE WHEN @outcome='Complete' THEN 1 ELSE 0 END OR
    NOT EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND Generation+N'!'=@generation COLLATE Latin1_General_100_BIN2+N'!'
     AND LOWER(CONVERT(nvarchar(36),SessionId)) COLLATE Latin1_General_100_BIN2=@session AND DATALENGTH(@session)=72) OR
    @endpoint IS NULL OR DATALENGTH(@endpoint) NOT BETWEEN 22 AND 512 OR
    LEFT(@endpoint,10) COLLATE Latin1_General_100_BIN2<>'offline://' OR SUBSTRING(@endpoint,11,1) COLLATE Latin1_General_100_BIN2 NOT LIKE '[0-9A-Za-z]' OR @endpoint COLLATE Latin1_General_100_BIN2 LIKE '%[^!-~]%' OR
    EXISTS(SELECT 1 FROM @resultFields WHERE
     (Name='ReaderVersion' AND Value+N'!'<>'opening-reader-2!') OR (Name='PolicyVersion' AND Value+N'!'<>'opening-policy-2!') OR
     (Name='Trust' AND Value+N'!'<>'EndpointAttested!') OR (Name='Scope' AND Value+N'!'<>'AllSupportedAccountAssets!') OR
     (Name='StateAuthentication' AND Value+N'!'<>'NotAuthenticated!') OR (Name='HistoryCompleteness' AND Value+N'!'<>'NotAssessed!') OR
     (Name='Lifecycle' AND Value+N'!' NOT IN('Unknown!','CreationDeletionRecreationAndResetContinuityUnknown!')) OR
     (Name='TrustLineOutcome' AND Value+N'!' NOT IN('Observed!','TrustLineAbsent!','NotAssessed!')))
    THROW 51902,'Invalid opening provenance.',1;
   DECLARE @boundaryFields int=(SELECT COUNT(*) FROM @resultFields WHERE Name IN('Predecessor','PredecessorHash','FirstIncluded','FirstIncludedHash') AND Kind<>0);
   IF @boundaryFields NOT IN(0,4) OR (@boundaryFields=4 AND
    (@p IS NULL OR @f IS NULL OR @p NOT BETWEEN 1 AND 4294967294 OR @f<>@p+1 OR
     @pText<>CONVERT(nvarchar(20),@p) OR @fText<>CONVERT(nvarchar(20),@f) OR
     ISNULL(DATALENGTH(@pHash),0)<>128 OR ISNULL(DATALENGTH(@fHash),0)<>128 OR @pHash=@fHash OR
     @pHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%' OR @fHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'))
    THROW 51902,'Invalid opening boundary.',1;
   DECLARE @assetCount int=(SELECT COUNT(*) FROM OPENJSON(@assetJson));
   IF @assetCount>16 OR EXISTS(SELECT 1 FROM OPENJSON(@assetJson) WHERE type<>5) THROW 51902,'Invalid opening asset array.',1;
   DECLARE @assetFields TABLE(AssetIndex int,Name nvarchar(4000) COLLATE Latin1_General_100_BIN2,Value nvarchar(max) COLLATE Latin1_General_100_BIN2,Kind int);
   INSERT @assetFields SELECT CONVERT(int,a.[key]),p.[key],p.value,p.type FROM OPENJSON(@assetJson) a CROSS APPLY OPENJSON(a.value) p;
   IF EXISTS(SELECT 1 FROM OPENJSON(@assetJson) a LEFT JOIN @assetFields p ON p.AssetIndex=CONVERT(int,a.[key])
    GROUP BY a.[key] HAVING COUNT(p.Name)<>5 OR
     SUM(CASE WHEN p.Name+N'!'='Currency!' AND p.Kind=1 THEN 1 ELSE 0 END)<>1 OR
     SUM(CASE WHEN p.Name+N'!'='Issuer!' AND p.Kind IN(0,1) THEN 1 ELSE 0 END)<>1 OR
     SUM(CASE WHEN p.Name+N'!'='Quantity!' AND p.Kind=1 THEN 1 ELSE 0 END)<>1 OR
     SUM(CASE WHEN p.Name+N'!'='Unit!' AND p.Kind=1 THEN 1 ELSE 0 END)<>1 OR
     SUM(CASE WHEN p.Name+N'!'='Interpretation!' AND p.Kind=1 THEN 1 ELSE 0 END)<>1)
    THROW 51902,'Invalid opening asset structure.',1;
   DECLARE @assets TABLE(Currency nvarchar(max) COLLATE Latin1_General_100_BIN2,Issuer nvarchar(max) COLLATE Latin1_General_100_BIN2,
    Quantity nvarchar(max) COLLATE Latin1_General_100_BIN2,Unit nvarchar(max) COLLATE Latin1_General_100_BIN2,Interpretation nvarchar(max) COLLATE Latin1_General_100_BIN2);
   INSERT @assets SELECT MAX(CASE WHEN Name='Currency' THEN Value END),MAX(CASE WHEN Name='Issuer' THEN Value END),
    MAX(CASE WHEN Name='Quantity' THEN Value END),MAX(CASE WHEN Name='Unit' THEN Value END),MAX(CASE WHEN Name='Interpretation' THEN Value END)
    FROM @assetFields GROUP BY AssetIndex;
   IF EXISTS(SELECT 1 FROM @assets WHERE DATALENGTH(Quantity) NOT BETWEEN 2 AND 516) THROW 51902,'Invalid opening quantity length.',1;
   DECLARE @digitPosition int=1,@quantityLength int=(SELECT MAX(DATALENGTH(Quantity)/2) FROM @assets);
   WHILE @digitPosition<=@quantityLength
   BEGIN
    IF EXISTS(SELECT 1 FROM @assets CROSS APPLY(VALUES(UNICODE(SUBSTRING(Quantity,@digitPosition,1)))) code(Value)
     WHERE @digitPosition<=DATALENGTH(Quantity)/2 AND NOT(code.Value BETWEEN 48 AND 57 OR code.Value IN(45,46)))
     THROW 51902,'Invalid opening quantity characters.',1;
    SET @digitPosition+=1;
   END;
   IF EXISTS(SELECT 1 FROM @assets WHERE
    portfolio.CanonicalQuantity(CONVERT(varchar(300),Quantity),CASE WHEN Issuer IS NULL THEN 1 ELSE 0 END)<>1 OR
    NOT ((Issuer IS NULL AND Currency+N'!'='XRP!' AND Unit+N'!'='drops!' AND Interpretation+N'!'='Native!' AND
           ISNULL(TRY_CONVERT(decimal(20,0),Quantity),-1) BETWEEN 0 AND 18446744073709551615) OR
         (Issuer IS NOT NULL AND DATALENGTH(Issuer) BETWEEN 50 AND 70 AND DATALENGTH(Issuer)=2*LEN(Issuer) AND Issuer<>@address AND
          Issuer NOT LIKE N'%[^rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz]%' AND portfolio.ClassicAddress(CONVERT(varchar(100),Issuer))=1 AND
          ((DATALENGTH(Currency)=6 AND Currency NOT LIKE '%[^0-9A-Z]%' AND Currency<>'XRP') OR
           (DATALENGTH(Currency)=80 AND Currency NOT LIKE '%[^0-9A-F]%' AND LEFT(Currency,2)<>'00')) AND Unit+N'!'='issued-units!' AND
          ((LEFT(Quantity,1)<>'-' AND Interpretation+N'!'='HolderClaim!') OR
           (LEFT(Quantity,1)='-' AND Interpretation+N'!'='IssuerLiabilityUnsupported!' AND @complete=0 AND @outcome IN
            ('UnsupportedInterpretation','UnsupportedAssetLimit','IncompletePagination','HistoricalStateUnavailable','GenerationOrSessionChanged'))))))
    OR EXISTS(SELECT 1 FROM @assets GROUP BY Currency,Issuer HAVING COUNT(*)>1)
    OR (@assetCount>0 AND (@boundaryFields<>4 OR (SELECT COUNT(*) FROM @assets WHERE Issuer IS NULL)<>1))
    OR (@complete=0 AND @lineOutcome<>'NotAssessed')
    THROW 51902,'Invalid opening assets.',1;
   IF @complete=1 BEGIN
    IF @valid=0 OR EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND DeadlineUtc<=@now) OR @boundaryFields<>4 OR @assetCount=0 OR
     @lineOutcome<>CASE WHEN @assetCount=1 THEN 'TrustLineAbsent' ELSE 'Observed' END OR
     JSON_VALUE(@Result,'$.Lifecycle') COLLATE Latin1_General_100_BIN2+N'!'<>'CreationDeletionRecreationAndResetContinuityUnknown!' OR
     EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Fence=@Fence AND RecordedUtc IS NULL)
     THROW 51904,'Incomplete or stale publication.',1;
    -- Bind the typed result to an ordered, successful current-fence transcript. The worker interprets the retained XRPL payloads.
    DECLARE @reads TABLE(Attempt bigint,Probe varchar(96) COLLATE Latin1_General_100_BIN2,RequestJson nvarchar(max),ResponseJson nvarchar(max));
    INSERT @reads SELECT x.Attempt,x.Probe,
     CONVERT(nvarchar(max),CONVERT(varchar(max),q.Payload) COLLATE Latin1_General_100_BIN2_UTF8),
     CONVERT(nvarchar(max),CONVERT(varchar(max),r.Payload) COLLATE Latin1_General_100_BIN2_UTF8)
     FROM opening.Exchange x JOIN opening.Evidence q ON q.Hash=x.RequestHash JOIN opening.Evidence r ON r.Hash=x.ResponseHash
     WHERE x.JobId=@JobId AND x.Fence=@Fence AND x.RecordedUtc IS NOT NULL AND x.Failure IS NULL;
    IF EXISTS(SELECT 1 FROM @reads WHERE ISJSON(RequestJson,OBJECT)<>1 OR ISJSON(ResponseJson,OBJECT)<>1)
     THROW 51904,'Malformed retained opening evidence.',1;
    IF EXISTS(SELECT 1 FROM @reads WHERE ISNULL(JSON_VALUE(ResponseJson,'$.result.status'),'') COLLATE Latin1_General_100_BIN2+N'!'<>'success!')
     THROW 51904,'Unsuccessful retained opening evidence.',1;
    DECLARE @initialAttempt bigint,@finalAttempt bigint,@initialHead bigint,@finalHead bigint,@initialHash nvarchar(4000),@finalHash nvarchar(4000),
     @accountAttempt bigint,@pRead bigint,@fRead bigint,@pRecheck bigint,@fRecheck bigint,@lastPage bigint,@pageCount int;
    SELECT @initialAttempt=Attempt,@initialHead=TRY_CONVERT(bigint,JSON_VALUE(ResponseJson,'$.result.info.validated_ledger.seq')),
     @initialHash=JSON_VALUE(ResponseJson,'$.result.info.validated_ledger.hash') FROM @reads
     WHERE Probe='identity' AND JSON_VALUE(ResponseJson,'$.result.info.network_id')='1';
    SELECT @finalAttempt=Attempt,@finalHead=TRY_CONVERT(bigint,JSON_VALUE(ResponseJson,'$.result.info.validated_ledger.seq')),
     @finalHash=JSON_VALUE(ResponseJson,'$.result.info.validated_ledger.hash') FROM @reads
     WHERE Probe='identity_final' AND JSON_VALUE(ResponseJson,'$.result.info.network_id')='1';
    IF @initialAttempt IS NULL OR @finalAttempt IS NULL OR @initialHead IS NULL OR @finalHead IS NULL OR
     @initialHead NOT BETWEEN @f AND 4294967295 OR @finalHead NOT BETWEEN @initialHead AND 4294967295 OR
     ISNULL(DATALENGTH(@initialHash),0)<>128 OR ISNULL(DATALENGTH(@finalHash),0)<>128 OR
     @initialHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%' OR @finalHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%' OR
     (@initialHead=@finalHead AND @initialHash<>@finalHash COLLATE Latin1_General_100_BIN2) OR
     (@initialHead<>@finalHead AND @initialHash=@finalHash COLLATE Latin1_General_100_BIN2) OR
     NOT EXISTS(SELECT 1 FROM @reads WHERE Probe=CONCAT('header:',@initialHead) AND Attempt>@initialAttempt AND
      JSON_VALUE(ResponseJson,'$.result.ledger_hash') COLLATE Latin1_General_100_BIN2=@initialHash)
     THROW 51904,'Missing or contradictory retained identity evidence.',1;
    DECLARE @boundaryReads TABLE(Probe varchar(96),Attempt bigint);
    INSERT @boundaryReads
    SELECT e.Probe,e.Attempt FROM @reads e CROSS JOIN (VALUES (@p,@pHash),(@f,@fHash)) boundary(Seq,Hash)
    WHERE (e.Probe=CONCAT('header:',Seq) AND JSON_VALUE(e.RequestJson,'$.params[0].ledger_index')=CONVERT(varchar(20),Seq) OR
           e.Probe=CONCAT('recheck:',Seq) AND JSON_VALUE(e.RequestJson,'$.params[0].ledger_hash') COLLATE Latin1_General_100_BIN2=Hash)
     AND JSON_VALUE(e.ResponseJson,'$.result.validated')='true'
     AND JSON_VALUE(e.ResponseJson,'$.result.ledger_index')=CONVERT(varchar(20),Seq)
     AND JSON_VALUE(e.ResponseJson,'$.result.ledger_hash') COLLATE Latin1_General_100_BIN2=Hash
     AND JSON_VALUE(e.ResponseJson,'$.result.ledger.ledger_hash') COLLATE Latin1_General_100_BIN2=Hash
     AND JSON_VALUE(e.ResponseJson,'$.result.ledger.ledger_index')=CONVERT(varchar(20),Seq)
     AND JSON_VALUE(e.ResponseJson,'$.result.ledger.closed')='true'
     AND (Seq=@p OR JSON_VALUE(e.ResponseJson,'$.result.ledger.parent_hash') COLLATE Latin1_General_100_BIN2=@pHash)
     AND TRY_CONVERT(bigint,JSON_VALUE(e.ResponseJson,'$.result.ledger.close_time')) BETWEEN 0 AND 4294967295
     AND CASE WHEN TRY_CONVERT(bigint,JSON_VALUE(e.ResponseJson,'$.result.ledger.close_time')) <
      DATEDIFF_BIG(second,CONVERT(date,'20000101'),@openingDate) THEN 1 ELSE 0 END=CASE WHEN Seq=@p THEN 1 ELSE 0 END;
    SELECT @pRead=Attempt FROM @boundaryReads WHERE Probe=CONCAT('header:',@p);
    SELECT @fRead=Attempt FROM @boundaryReads WHERE Probe=CONCAT('header:',@f);
    SELECT @pRecheck=Attempt FROM @boundaryReads WHERE Probe=CONCAT('recheck:',@p);
    SELECT @fRecheck=Attempt FROM @boundaryReads WHERE Probe=CONCAT('recheck:',@f);
    DECLARE @stateReads TABLE(Probe varchar(96),Attempt bigint,Page int,RequestMarker nvarchar(max) COLLATE Latin1_General_100_BIN2,
      ResponseMarker nvarchar(max) COLLATE Latin1_General_100_BIN2,RequestMarkerType int,ResponseMarkerType int);
    INSERT @stateReads SELECT e.Probe,e.Attempt,TRY_CONVERT(int,SUBSTRING(e.Probe,7,96)),qm.Value,rm.Value,qm.type,rm.type
     FROM @reads e
     OUTER APPLY(SELECT value,type FROM OPENJSON(e.RequestJson,'$.params[0]') WHERE [key]=N'marker') qm
     OUTER APPLY(SELECT value,type FROM OPENJSON(e.ResponseJson,'$.result') WHERE [key]=N'marker') rm
     WHERE (e.Probe='account_info' OR e.Probe LIKE 'lines:%')
      AND JSON_VALUE(e.RequestJson,'$.params[0].account') COLLATE Latin1_General_100_BIN2=@address
      AND JSON_VALUE(e.RequestJson,'$.params[0].ledger_hash') COLLATE Latin1_General_100_BIN2=@pHash
      AND JSON_VALUE(e.ResponseJson,'$.result.validated')='true'
      AND JSON_VALUE(e.ResponseJson,'$.result.ledger_index')=CONVERT(varchar(20),@p)
      AND JSON_VALUE(e.ResponseJson,'$.result.ledger_hash') COLLATE Latin1_General_100_BIN2=@pHash
      AND ((e.Probe='account_info' AND JSON_VALUE(e.ResponseJson,'$.result.account_data.Account') COLLATE Latin1_General_100_BIN2=@address) OR
           (e.Probe LIKE 'lines:%' AND JSON_VALUE(e.ResponseJson,'$.result.account') COLLATE Latin1_General_100_BIN2=@address AND
            ISJSON(JSON_QUERY(e.ResponseJson,'$.result.lines'),ARRAY)=1));
    SELECT @accountAttempt=Attempt FROM @stateReads WHERE Probe='account_info';
    SELECT @pageCount=COUNT(*),@lastPage=MAX(Attempt) FROM @stateReads WHERE Page IS NOT NULL;
    IF @pRead IS NULL OR @fRead IS NULL OR @pRecheck IS NULL OR @fRecheck IS NULL OR @accountAttempt IS NULL OR
     NOT (@initialAttempt<@pRead AND @initialAttempt<@fRead AND @pRead<@accountAttempt AND @fRead<@accountAttempt AND
          @accountAttempt<@lastPage AND @lastPage<@pRecheck AND @pRecheck<@fRecheck AND @fRecheck<@finalAttempt) OR
     @pageCount NOT BETWEEN 1 AND 16 OR
     (SELECT COUNT(*) FROM @reads WHERE Probe LIKE 'lines:%')<>@pageCount OR
     EXISTS(SELECT 1 FROM @stateReads s LEFT JOIN @stateReads prev ON prev.Page=s.Page-1
       WHERE s.Page IS NOT NULL AND (s.Page>=@pageCount OR s.Attempt<=@accountAttempt OR
        (s.Page=0 AND s.RequestMarkerType IS NOT NULL) OR
        (s.Page>0 AND (prev.Page IS NULL OR prev.Attempt>=s.Attempt OR prev.ResponseMarkerType IS NULL OR
         s.RequestMarkerType IS NULL OR s.RequestMarkerType<>prev.ResponseMarkerType OR
         (s.RequestMarkerType<>5 AND ISNULL(s.RequestMarker,N'')+N'!'<>ISNULL(prev.ResponseMarker,N'')+N'!'))) OR
        (s.Page=@pageCount-1 AND s.ResponseMarkerType IS NOT NULL) OR
        s.ResponseMarkerType NOT IN(1,2,5)))
     THROW 51904,'Missing or contradictory retained boundary or state evidence.',1;
   END;
   INSERT opening.Terminal VALUES(@JobId,@outcome,@Result,HASHBYTES('SHA2_256',@Result),@complete,@now);
   UPDATE opening.Job SET State='Terminal',Worker=NULL,LeaseUtc=NULL WHERE JobId=@JobId;
  END ELSE THROW 51902,'Invalid worker operation.',1;
  COMMIT;
 END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK; THROW; END CATCH;
END;
