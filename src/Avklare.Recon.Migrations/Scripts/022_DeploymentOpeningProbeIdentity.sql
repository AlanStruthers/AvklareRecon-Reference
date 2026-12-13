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
   IF @method IS NULL OR NOT ((@Probe='identity' AND @method COLLATE Latin1_General_100_BIN2='server_info') OR
    (@Probe='account_info' AND @method COLLATE Latin1_General_100_BIN2='account_info') OR
    (@Probe LIKE 'header:%' AND @method COLLATE Latin1_General_100_BIN2='ledger' AND (SUBSTRING(@Probe,8,96)='validated' OR
     (TRY_CONVERT(bigint,SUBSTRING(@Probe,8,96)) BETWEEN 1 AND 4294967295 AND SUBSTRING(@Probe,8,96)=CONVERT(varchar(20),TRY_CONVERT(bigint,SUBSTRING(@Probe,8,96)))))) OR
    (@Probe LIKE 'lines:%' AND @method COLLATE Latin1_General_100_BIN2='account_lines' AND TRY_CONVERT(int,SUBSTRING(@Probe,7,96)) BETWEEN 0 AND 15 AND
     SUBSTRING(@Probe,7,96)=CONVERT(varchar(20),TRY_CONVERT(int,SUBSTRING(@Probe,7,96))))) THROW 51902,'Unsupported read dispatch.',1;
   IF EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND RecordedUtc IS NULL AND Fence=@Fence) THROW 51906,'An exchange is already in flight.',1;
   IF EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND (Attempts>=96 OR ChargedBytes>14680064)) OR
    (SELECT COUNT(*) FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe)>=2 OR
    (@Probe LIKE 'header:%' AND NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe) AND
     (SELECT COUNT(DISTINCT Probe) FROM opening.Exchange WHERE JobId=@JobId AND Probe LIKE 'header:%')>=32) OR
    (@Probe LIKE 'lines:%' AND NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND Probe=@Probe) AND
     (SELECT COUNT(DISTINCT Probe) FROM opening.Exchange WHERE JobId=@JobId AND Probe LIKE 'lines:%')>=16) THROW 51905,'Opening exchange budget exhausted.',1;
   DECLARE @requestHash binary(32)=HASHBYTES('SHA2_256',@Request);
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
   IF @Result IS NULL OR ISJSON(@Result)<>1 OR DATALENGTH(@Result)>32768 THROW 51902,'Invalid opening publication.',1;
   DECLARE @outcome varchar(40)=JSON_VALUE(@Result,'$.Outcome'),@complete bit=CASE WHEN JSON_VALUE(@Result,'$.Complete')='true' THEN 1 ELSE 0 END;
   IF @outcome IS NULL OR @outcome NOT IN('Complete','HistoricalStateUnavailable','AccountAbsent','GenerationOrSessionChanged','UnsupportedInterpretation','UnsupportedAssetLimit','IncompletePagination','Unavailable','CancelledOrTimeout') OR
    ISNULL(JSON_VALUE(@Result,'$.Generation'),'') COLLATE Latin1_General_100_BIN2<>(SELECT Generation FROM opening.Job WHERE JobId=@JobId) OR
    ISNULL(TRY_CONVERT(uniqueidentifier,JSON_VALUE(@Result,'$.SessionId')),CONVERT(uniqueidentifier,0x0))<>(SELECT SessionId FROM opening.Job WHERE JobId=@JobId) OR
    ISNULL(JSON_VALUE(@Result,'$.Trust'),'')<>'EndpointAttested' OR ISNULL(JSON_VALUE(@Result,'$.ReaderVersion'),'')<>'opening-reader-1' OR ISNULL(JSON_VALUE(@Result,'$.PolicyVersion'),'')<>'opening-policy-1' OR
    NOT EXISTS(SELECT 1 FROM OPENJSON(@Result) WHERE [key] COLLATE Latin1_General_100_BIN2='Complete' AND type=3 AND value IN('true','false'))
    THROW 51902,'Invalid opening provenance.',1;
   IF @complete=1 AND (@outcome<>'Complete' OR @valid=0 OR EXISTS(SELECT 1 FROM opening.Job WHERE JobId=@JobId AND DeadlineUtc<=@now) OR
    ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@Result,'$.Predecessor')),0)<1 OR
    ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@Result,'$.FirstIncluded')),0)<>ISNULL(TRY_CONVERT(bigint,JSON_VALUE(@Result,'$.Predecessor')),0)+1 OR
    ISNULL(DATALENGTH(JSON_VALUE(@Result,'$.PredecessorHash')),0)<>128 OR ISNULL(DATALENGTH(JSON_VALUE(@Result,'$.FirstIncludedHash')),0)<>128 OR
    (SELECT COUNT(*) FROM OPENJSON(@Result,'$.Assets')) NOT BETWEEN 1 AND 16 OR
    NOT EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND ResponseHash IS NOT NULL) OR
    EXISTS(SELECT 1 FROM opening.Exchange WHERE JobId=@JobId AND RecordedUtc IS NULL)) THROW 51904,'Incomplete or stale publication.',1;
   INSERT opening.Terminal VALUES(@JobId,@outcome,@Result,HASHBYTES('SHA2_256',@Result),@complete,@now);
   UPDATE opening.Job SET State='Terminal',Worker=NULL,LeaseUtc=NULL WHERE JobId=@JobId;
  END ELSE THROW 51902,'Invalid worker operation.',1;
  COMMIT;
 END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK; THROW; END CATCH;
END;
