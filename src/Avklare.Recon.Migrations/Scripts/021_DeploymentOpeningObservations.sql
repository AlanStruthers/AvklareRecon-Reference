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
CREATE SCHEMA opening AUTHORIZATION dbo;
GO
CREATE ROLE AvklareOpeningRuntime AUTHORIZATION dbo;
CREATE ROLE AvklareOpeningWorker AUTHORIZATION dbo;
CREATE TABLE opening.Policy(
 Id int NOT NULL PRIMARY KEY CHECK(Id=1), Generation varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
 OwnerJobs int NOT NULL CHECK(OwnerJobs BETWEEN 1 AND 8), GlobalJobs int NOT NULL CHECK(GlobalJobs BETWEEN 1 AND 128),
 OwnerDaily int NOT NULL CHECK(OwnerDaily BETWEEN 1 AND 6), GlobalDaily int NOT NULL CHECK(GlobalDaily BETWEEN 1 AND 100),
 GlobalMinute int NOT NULL CHECK(GlobalMinute BETWEEN 1 AND 10), OwnerIntervalSeconds int NOT NULL CHECK(OwnerIntervalSeconds BETWEEN 1 AND 86400));
INSERT opening.Policy VALUES(1,'offline-policy-generation-1',8,128,6,100,10,60);
CREATE TABLE opening.Job(
 JobId uniqueidentifier NOT NULL PRIMARY KEY, OwnerId nvarchar(64) NOT NULL, SessionStamp nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
 WalletId uniqueidentifier NOT NULL, OriginalVersion bigint NOT NULL, OpeningDate date NOT NULL, Address varchar(35) COLLATE Latin1_General_100_BIN2 NOT NULL,
 RequestHash binary(32) NOT NULL, Generation varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, SessionId uniqueidentifier NOT NULL,
 State varchar(10) NOT NULL CHECK(State IN('Queued','Running','Terminal')), Fence bigint NOT NULL CHECK(Fence>=0),
 Worker uniqueidentifier NULL, LeaseUtc datetime2 NULL, DeadlineUtc datetime2 NULL, CreatedUtc datetime2 NOT NULL,
 Claims int NOT NULL CHECK(Claims BETWEEN 0 AND 3), Attempts int NOT NULL CHECK(Attempts BETWEEN 0 AND 96),
 ChargedBytes int NOT NULL CHECK(ChargedBytes BETWEEN 0 AND 16777216),
 CONSTRAINT FK_OpeningOwner FOREIGN KEY(OwnerId) REFERENCES [identity].AspNetUsers(Id),
 CONSTRAINT FK_OpeningRevision FOREIGN KEY(WalletId,OriginalVersion) REFERENCES portfolio.Revision(WalletId,Version));
CREATE TABLE opening.Evidence(Hash binary(32) NOT NULL PRIMARY KEY, Payload varbinary(max) NOT NULL CHECK(DATALENGTH(Payload) BETWEEN 1 AND 2097152),
 CONSTRAINT CK_OpeningEvidenceHash CHECK(Hash=HASHBYTES('SHA2_256',Payload)));
CREATE TABLE opening.Exchange(
 JobId uniqueidentifier NOT NULL, Attempt bigint NOT NULL, Fence bigint NOT NULL, Probe varchar(96) COLLATE Latin1_General_100_BIN2 NOT NULL,
 RequestHash binary(32) NOT NULL, ResponseHash binary(32) NULL, Failure varchar(32) NULL, DispatchedUtc datetime2 NOT NULL, RecordedUtc datetime2 NULL,
 CONSTRAINT PK_OpeningExchange PRIMARY KEY(JobId,Attempt),
 CONSTRAINT FK_OpeningExchangeJob FOREIGN KEY(JobId) REFERENCES opening.Job(JobId),
 CONSTRAINT FK_OpeningRequest FOREIGN KEY(RequestHash) REFERENCES opening.Evidence(Hash),
 CONSTRAINT FK_OpeningResponse FOREIGN KEY(ResponseHash) REFERENCES opening.Evidence(Hash));
CREATE TABLE opening.Terminal(
 JobId uniqueidentifier NOT NULL PRIMARY KEY, Outcome varchar(40) NOT NULL, Result nvarchar(max) NULL CHECK(Result IS NULL OR (ISJSON(Result)=1 AND DATALENGTH(Result)<=32768)),
 ResultHash binary(32) NULL, Complete bit NOT NULL, RecordedUtc datetime2 NOT NULL,
 CONSTRAINT CK_OpeningResultHash CHECK((Result IS NULL AND ResultHash IS NULL AND Complete=0) OR (Result IS NOT NULL AND ResultHash=HASHBYTES('SHA2_256',Result))),
 CONSTRAINT FK_OpeningTerminalJob FOREIGN KEY(JobId) REFERENCES opening.Job(JobId));
CREATE TABLE opening.Selection(
 OwnerId nvarchar(64) NOT NULL, OperationId uniqueidentifier NOT NULL, JobId uniqueidentifier NOT NULL, WalletId uniqueidentifier NOT NULL,
 OriginalVersion bigint NOT NULL, AcceptedUtc datetime2 NOT NULL,
 CONSTRAINT PK_OpeningSelection PRIMARY KEY(OwnerId,OperationId),
 CONSTRAINT UQ_OpeningSelection UNIQUE(OwnerId,JobId),
 CONSTRAINT FK_OpeningSelectionJob FOREIGN KEY(JobId) REFERENCES opening.Terminal(JobId),
 CONSTRAINT FK_OpeningSelectionRevision FOREIGN KEY(WalletId,OriginalVersion) REFERENCES portfolio.Revision(WalletId,Version));
GO
CREATE PROCEDURE opening.Owner
 @ActorId nvarchar(64),@SessionStamp nvarchar(256),@Action varchar(12),@OperationId uniqueidentifier=NULL,
 @WalletId uniqueidentifier=NULL,@ExpectedVersion bigint=NULL,@JobId uniqueidentifier=NULL AS
BEGIN
 SET NOCOUNT ON; SET XACT_ABORT ON;
 BEGIN TRY
  BEGIN TRANSACTION;
  DECLARE @write bit=CASE WHEN @Action IN('Read','Selections') THEN 0 ELSE 1 END;
  EXEC portfolio.Authorize @ActorId,@SessionStamp,@write;
  DECLARE @lock int,@resource nvarchar(255)=N'AvklarePortfolio:'+@ActorId,@now datetime2=SYSUTCDATETIME();
  EXEC @lock=sys.sp_getapplock @Resource='AvklareOpeningBudget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @lock<0 THROW 51901,'Opening request unavailable.',1;
  EXEC @lock=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @lock<0 THROW 51901,'Opening request unavailable.',1;
  IF @Action IN('Read','Selections') BEGIN
   IF @Action='Read'
    SELECT j.JobId,j.WalletId,j.OriginalVersion,CONVERT(datetime2,j.OpeningDate) OpeningDate,j.Address,j.Generation,j.SessionId,j.State,j.Fence,t.Result,j.CreatedUtc,j.DeadlineUtc
     FROM opening.Job j LEFT JOIN opening.Terminal t ON t.JobId=j.JobId WHERE j.OwnerId=@ActorId AND j.WalletId=@WalletId ORDER BY j.CreatedUtc DESC;
   ELSE SELECT OperationId,JobId,WalletId,OriginalVersion,AcceptedUtc FROM opening.Selection WHERE OwnerId=@ActorId AND WalletId=@WalletId ORDER BY AcceptedUtc;
   COMMIT; RETURN;
  END;
  IF @OperationId IS NULL OR @OperationId=CONVERT(uniqueidentifier,0x0) THROW 51902,'Invalid opening operation.',1;
  DECLARE @generation varchar(64),@ownerJobs int,@globalJobs int,@ownerDaily int,@globalDaily int,@minute int,@interval int;
  SELECT @generation=Generation,@ownerJobs=OwnerJobs,@globalJobs=GlobalJobs,@ownerDaily=OwnerDaily,@globalDaily=GlobalDaily,@minute=GlobalMinute,@interval=OwnerIntervalSeconds
   FROM opening.Policy WITH(HOLDLOCK) WHERE Id=1;
  IF @generation IS NULL THROW 51901,'Opening policy unavailable.',1;
  IF @Action='Reserve' BEGIN
   DECLARE @request nvarchar(max)=(SELECT @WalletId WalletId,@ExpectedVersion OriginalVersion FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),@hash binary(32),@prior binary(32);
   SET @hash=HASHBYTES('SHA2_256',@request);
   SELECT @prior=RequestHash FROM opening.Job WHERE OwnerId=@ActorId AND JobId=@OperationId;
   IF @prior IS NOT NULL BEGIN
    IF @prior<>@hash THROW 51903,'Conflicting opening retry.',1;
   END ELSE BEGIN
    DECLARE @date date,@address varchar(35);
    SELECT @date=OpeningDate,@address=Address FROM portfolio.Wallet WITH(UPDLOCK,HOLDLOCK)
     WHERE OwnerId=@ActorId AND WalletId=@WalletId AND Version=@ExpectedVersion AND State='Pending';
    IF @date IS NULL OR @date>CONVERT(date,@now) OR @date<DATEADD(day,-7,CONVERT(date,@now)) THROW 51904,'Opening request refused or stale.',1;
    -- Reservations retain the full 16 MiB allowance forever: capacity never depends on cleanup or successful completion.
    IF (SELECT COUNT(*) FROM opening.Job WHERE OwnerId=@ActorId)>=@ownerJobs OR (SELECT COUNT(*) FROM opening.Job)>=@globalJobs OR
     (SELECT COUNT(*) FROM opening.Job WHERE OwnerId=@ActorId AND CreatedUtc>=CONVERT(date,@now))>=@ownerDaily OR
     (SELECT COUNT(*) FROM opening.Job WHERE CreatedUtc>=CONVERT(date,@now))>=@globalDaily OR
     (SELECT COUNT(*) FROM opening.Job WHERE CreatedUtc>=DATEADD(second,-60,@now))>=@minute OR
     EXISTS(SELECT 1 FROM opening.Job WHERE OwnerId=@ActorId AND CreatedUtc>DATEADD(second,-@interval,@now)) OR
     EXISTS(SELECT 1 FROM opening.Job WHERE OwnerId=@ActorId AND State<>'Terminal') OR
     (SELECT COUNT(*) FROM opening.Job WHERE State<>'Terminal')>=2 THROW 51905,'Opening capacity reached.',1;
    INSERT opening.Job VALUES(@OperationId,@ActorId,@SessionStamp,@WalletId,@ExpectedVersion,@date,@address,@hash,@generation,NEWID(),'Queued',0,NULL,NULL,NULL,@now,0,0,0);
   END;
   SELECT j.JobId,j.WalletId,j.OriginalVersion,CONVERT(datetime2,j.OpeningDate) OpeningDate,j.Address,j.Generation,j.SessionId,j.State,j.Fence,t.Result,j.CreatedUtc,j.DeadlineUtc
    FROM opening.Job j LEFT JOIN opening.Terminal t ON t.JobId=j.JobId WHERE j.OwnerId=@ActorId AND j.JobId=@OperationId;
  END ELSE IF @Action='Accept' BEGIN
   IF EXISTS(SELECT 1 FROM opening.Selection WHERE OwnerId=@ActorId AND OperationId=@OperationId) BEGIN
    IF NOT EXISTS(SELECT 1 FROM opening.Selection WHERE OwnerId=@ActorId AND OperationId=@OperationId AND JobId=@JobId) THROW 51903,'Conflicting acceptance retry.',1;
   END ELSE BEGIN
    IF NOT EXISTS(SELECT 1 FROM opening.Job j JOIN opening.Terminal t ON t.JobId=j.JobId JOIN portfolio.Wallet w ON w.WalletId=j.WalletId
     WHERE j.JobId=@JobId AND j.OwnerId=@ActorId AND w.OwnerId=@ActorId AND w.State='Pending' AND w.Version=j.OriginalVersion
      AND w.OpeningDate=j.OpeningDate AND j.Generation=@generation AND t.Complete=1 AND t.Outcome='Complete')
     THROW 51904,'Opening observation unavailable or stale.',1;
    IF EXISTS(SELECT 1 FROM opening.Selection WHERE OwnerId=@ActorId AND JobId=@JobId) THROW 51903,'Observation already selected.',1;
    INSERT opening.Selection SELECT @ActorId,@OperationId,j.JobId,j.WalletId,j.OriginalVersion,@now FROM opening.Job j WHERE j.JobId=@JobId AND j.OwnerId=@ActorId;
   END;
  END ELSE THROW 51902,'Invalid opening operation.',1;
  COMMIT;
 END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK; THROW; END CATCH;
END;
GO
CREATE PROCEDURE opening.Work
 @Action varchar(12),@Worker uniqueidentifier,@JobId uniqueidentifier=NULL,@Fence bigint=NULL,
 @Probe varchar(96)=NULL,@Request varbinary(max)=NULL,@Attempt bigint=NULL,@Response varbinary(max)=NULL,@Failure varchar(32)=NULL,@Result nvarchar(max)=NULL AS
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
   IF @Request IS NULL OR DATALENGTH(@Request) NOT BETWEEN 1 AND 8192 OR @Probe IS NULL OR DATALENGTH(@Probe)>96 THROW 51902,'Invalid dispatch.',1;
   DECLARE @requestJson nvarchar(max)=CONVERT(nvarchar(max),CONVERT(varchar(max),@Request) COLLATE Latin1_General_100_BIN2_UTF8),@method varchar(32);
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
GO
GRANT EXECUTE ON opening.Owner TO AvklareOpeningRuntime;
GRANT VIEW DEFINITION ON SCHEMA::opening TO AvklareOpeningRuntime;
GRANT EXECUTE ON opening.Work TO AvklareOpeningWorker;
GRANT VIEW DEFINITION ON SCHEMA::opening TO AvklareOpeningWorker;

GO
GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareOpeningRuntime;
GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareOpeningWorker;
