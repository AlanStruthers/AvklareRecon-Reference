SET NOCOUNT ON;
IF SESSION_CONTEXT(N'AvklareDeploymentServer') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentDatabase') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentPrincipal') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentStream') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentOperation') IS NULL
 OR CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentServer'))
 OR DB_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentDatabase'))
 OR USER_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentPrincipal'))
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentStream'))<>N'avklare-curated-v1'
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentOperation'))<>N'Upgrade'
 THROW 52000,'Unexpected managed wallet deployment authorization.',1;
GO
CREATE SCHEMA managed AUTHORIZATION dbo;
GO
CREATE ROLE AvklareManagedRuntime AUTHORIZATION dbo;
CREATE TABLE managed.Policy(
    Id int NOT NULL PRIMARY KEY CHECK(Id=1),
    Generation varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
    FundingEpoch uniqueidentifier NULL,
    AmountDrops bigint NULL CHECK(AmountDrops BETWEEN 1 AND 100000000000000000),
    WalletFloorUtc datetime2(7) NOT NULL,
    CHECK((Generation IS NULL AND FundingEpoch IS NULL AND AmountDrops IS NULL)
        OR (Generation IS NOT NULL AND FundingEpoch IS NOT NULL AND AmountDrops IS NOT NULL AND DATALENGTH(Generation)>0)));
INSERT managed.Policy VALUES(1,NULL,NULL,NULL,'0001-01-01');
CREATE TABLE managed.Wallet(
    WalletId uniqueidentifier NOT NULL PRIMARY KEY REFERENCES portfolio.Wallet(WalletId),
    Envelope varbinary(93) NOT NULL CHECK(DATALENGTH(Envelope) BETWEEN 45 AND 93 AND SUBSTRING(Envelope,1,1)=0x01),
    CreatedUtc datetime2(7) NOT NULL);
CREATE TABLE managed.Operation(
    OperationId uniqueidentifier NOT NULL PRIMARY KEY,
    WalletId uniqueidentifier NOT NULL,
    OwnerId nvarchar(64) NOT NULL REFERENCES [identity].AspNetUsers(Id),
    Stamp nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Kind varchar(8) NOT NULL CHECK(Kind IN('Create','Fund')),
    RequestHash binary(32) NOT NULL,
    Label nvarchar(100) NULL,
    Version bigint NULL,
    Address varchar(35) COLLATE Latin1_General_100_BIN2 NULL,
    Generation varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
    Epoch uniqueidentifier NULL,
    AmountDrops bigint NULL,
    CreatedUtc datetime2(7) NOT NULL,
    State varchar(12) NOT NULL CHECK(State IN('Queued','Leased','Dispatch','Awaiting','Observing','Done','Unresolved','Refused','Quarantined')),
    Fence bigint NOT NULL DEFAULT 0,
    LeaseUtc datetime2(7) NULL,
    Claims tinyint NOT NULL DEFAULT 0 CHECK(Claims<=3),
    Passes tinyint NOT NULL DEFAULT 0 CHECK(Passes<=2),
    DispatchedUtc datetime2(7) NULL,
    AnchorIndex bigint NULL,
    AnchorHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    CHECK((Kind='Create' AND Label IS NOT NULL AND Generation IS NULL AND Epoch IS NULL AND AmountDrops IS NULL)
       OR (Kind='Fund' AND Label IS NULL AND Address IS NOT NULL AND Version IS NOT NULL AND Generation IS NOT NULL
           AND Epoch IS NOT NULL AND AmountDrops IS NOT NULL)),
    CHECK((DispatchedUtc IS NULL AND AnchorIndex IS NULL AND AnchorHash IS NULL)
       OR (Kind='Fund' AND DispatchedUtc IS NOT NULL AND AnchorIndex>=2 AND AnchorHash IS NOT NULL)));
CREATE UNIQUE INDEX UX_ManagedGenerationDispatch ON managed.Operation(WalletId,Generation)
    WHERE DispatchedUtc IS NOT NULL;
CREATE UNIQUE INDEX UX_ManagedCreationWallet ON managed.Operation(WalletId) WHERE Kind='Create';
CREATE TABLE managed.Receipt(
    OperationId uniqueidentifier NOT NULL PRIMARY KEY REFERENCES managed.Operation(OperationId),
    Outcome varchar(12) NOT NULL CHECK(Outcome IN('Acknowledged','Unknown')),
    TransactionHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    RecordedUtc datetime2(7) NOT NULL);
CREATE TABLE managed.Observation(
    OperationId uniqueidentifier NOT NULL REFERENCES managed.Operation(OperationId),
    Pass tinyint NOT NULL CHECK(Pass BETWEEN 1 AND 2),
    Outcome varchar(16) NOT NULL CHECK(Outcome IN('Unresolved','Observed','Attributable')),
    TransactionHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    LedgerHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
    LedgerIndex bigint NULL,
    Destination varchar(35) COLLATE Latin1_General_100_BIN2 NULL,
    Sender varchar(35) COLLATE Latin1_General_100_BIN2 NULL,
    DeliveredDrops bigint NULL,
    FeeDrops bigint NULL,
    EvidenceHash binary(32) NOT NULL,
    RecordedUtc datetime2(7) NOT NULL,
    PRIMARY KEY(OperationId,Pass));
GO
CREATE TRIGGER portfolio.ManagedCapacity ON portfolio.Wallet AFTER INSERT, UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(
        SELECT 1 FROM inserted i CROSS JOIN portfolio.Policy p
        WHERE p.PolicyId=1 AND i.State<>'Retired'
          AND NOT EXISTS(SELECT 1 FROM deleted d WHERE d.WalletId=i.WalletId AND d.State<>'Retired')
          AND (SELECT COUNT(*) FROM portfolio.Wallet w WHERE w.OwnerId=i.OwnerId AND w.State<>'Retired')+
              (SELECT COUNT(*) FROM managed.Operation q WHERE q.OwnerId=i.OwnerId AND q.Kind='Create' AND q.State IN('Queued','Leased')
                 AND NOT EXISTS(SELECT 1 FROM portfolio.Wallet own WHERE own.WalletId=q.WalletId))
              > CASE WHEN p.Mode='HostedDemo' AND p.WalletLimit>3 THEN 3 ELSE p.WalletLimit END)
        THROW 52001,'Portfolio capacity includes managed reservations.',1;
END;
GO
CREATE PROCEDURE managed.Owner
    @ActorId nvarchar(64), @SessionStamp nvarchar(256), @Action varchar(8),
    @OperationId uniqueidentifier=NULL, @WalletId uniqueidentifier=NULL, @Version bigint=NULL,
    @Label nvarchar(200)=NULL, @Epoch uniqueidentifier=NULL AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @write bit=CASE WHEN @Action='Read' THEN 0 ELSE 1 END;
        EXEC portfolio.Authorize @ActorId,@SessionStamp,@write;
        IF @Action='Read'
        BEGIN
            SELECT q.OperationId,q.WalletId,q.State,q.Address,q.Version,r.Outcome Receipt,o.Outcome Observation,
                CONVERT(varchar(20),o.DeliveredDrops) DeliveredDrops,CONVERT(varchar(20),o.FeeDrops) FeeDrops
            FROM managed.Operation q LEFT JOIN managed.Receipt r ON r.OperationId=q.OperationId
            OUTER APPLY(SELECT TOP(1) * FROM managed.Observation WHERE OperationId=q.OperationId ORDER BY Pass DESC) o
            WHERE q.OwnerId=@ActorId AND (@WalletId IS NULL OR q.WalletId=@WalletId)
            ORDER BY q.CreatedUtc DESC,q.OperationId;
            COMMIT;
            RETURN;
        END;
        IF @Action IS NULL OR @Action NOT IN('Create','Fund') OR @OperationId IS NULL OR @OperationId=CONVERT(uniqueidentifier,0x0)
            OR @WalletId IS NULL OR @WalletId=CONVERT(uniqueidentifier,0x0)
            OR (@Action='Create' AND (@Label IS NULL OR LEN(@Label) NOT BETWEEN 1 AND 100 OR DATALENGTH(@Label)>200
                 OR @Version IS NOT NULL OR @Epoch IS NOT NULL))
            OR (@Action='Fund' AND (@Label IS NOT NULL OR @Epoch IS NULL OR @Version IS NULL OR @Version<1))
            THROW 52002,'Invalid managed request.',1;
        DECLARE @now datetime2(7)=SYSUTCDATETIME(),@today date=CONVERT(date,SYSUTCDATETIME()),@ownerLock nvarchar(255)=N'AvklarePortfolio:'+@ActorId,@lock int;
        EXEC @lock=sys.sp_getapplock @Resource=@ownerLock,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
        IF @lock<0 THROW 52002,'Managed wallet lock unavailable.',1;
        DECLARE @hash binary(32)=HASHBYTES('SHA2_256',(SELECT @Action Action,@WalletId WalletId,@Version Version,@Label Label,@Epoch Epoch
            FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES));
        IF EXISTS(SELECT 1 FROM managed.Operation WHERE OperationId=@OperationId)
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM managed.Operation WHERE OperationId=@OperationId AND OwnerId=@ActorId AND RequestHash=@hash)
                THROW 52002,'Managed operation conflict.',1;
            COMMIT;
            RETURN;
        END;
        IF EXISTS(SELECT 1 FROM managed.Operation WHERE OwnerId=@ActorId AND State IN('Queued','Leased','Dispatch','Awaiting','Observing'))
            OR (SELECT COUNT(*) FROM managed.Operation WHERE State IN('Queued','Leased','Dispatch','Awaiting','Observing'))>=2
            THROW 52001,'Managed operation capacity reached.',1;
        DECLARE @address varchar(35),@generation varchar(64),@amount bigint;
        IF @Action='Create'
        BEGIN
            IF EXISTS(SELECT 1 FROM portfolio.Wallet WHERE WalletId=@WalletId)
               OR EXISTS(SELECT 1 FROM managed.Operation WHERE WalletId=@WalletId AND Kind='Create')
               OR (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Create')>=256
               OR (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Create' AND OwnerId=@ActorId)>=30
               OR NOT EXISTS(SELECT 1 FROM portfolio.Policy p WHERE p.PolicyId=1 AND
                   (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@ActorId AND State<>'Retired')+
                   (SELECT COUNT(*) FROM managed.Operation WHERE OwnerId=@ActorId AND Kind='Create' AND State IN('Queued','Leased'))
                     < CASE WHEN p.Mode='HostedDemo' AND p.WalletLimit>3 THEN 3 ELSE p.WalletLimit END AND
                   (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@ActorId)<p.RetainedWalletLimit)
               THROW 52001,'Managed creation capacity reached.',1;
        END
        ELSE
        BEGIN
            SELECT @address=w.Address,@generation=p.Generation,@amount=p.AmountDrops FROM portfolio.Wallet w
                JOIN managed.Wallet m ON m.WalletId=w.WalletId CROSS JOIN managed.Policy p
                WHERE w.WalletId=@WalletId AND w.OwnerId=@ActorId AND w.Version=@Version AND w.State='Pending'
                  AND p.Id=1 AND p.FundingEpoch=@Epoch AND m.CreatedUtc>=p.WalletFloorUtc;
            IF @address IS NULL OR @generation IS NULL OR
                EXISTS(SELECT 1 FROM managed.Operation WHERE WalletId=@WalletId AND Kind='Fund' AND
                    (State IN('Queued','Leased','Dispatch','Awaiting','Observing','Unresolved') OR (Generation=@generation AND DispatchedUtc IS NOT NULL))) OR
                (SELECT COUNT(*) FROM managed.Operation WHERE Kind='Fund')>=128
                THROW 52001,'Managed funding unavailable.',1;
        END;
        INSERT managed.Operation(OperationId,WalletId,OwnerId,Stamp,Kind,RequestHash,Label,Version,Address,Generation,Epoch,AmountDrops,CreatedUtc,State)
        VALUES(@OperationId,@WalletId,@ActorId,@SessionStamp,@Action,@hash,@Label,@Version,@address,@generation,@Epoch,@amount,@now,'Queued');
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE managed.Work
    @Action varchar(12), @OperationId uniqueidentifier=NULL, @Fence bigint=NULL,
    @Address varchar(100)=NULL, @Envelope varbinary(max)=NULL, @Epoch uniqueidentifier=NULL,
    @Generation varchar(64)=NULL, @AnchorIndex bigint=NULL, @AnchorHash varchar(128)=NULL,
    @Outcome varchar(16)=NULL, @TransactionHash varchar(128)=NULL, @LedgerHash varchar(128)=NULL,
    @LedgerIndex bigint=NULL, @Sender varchar(100)=NULL, @DeliveredDrops bigint=NULL, @FeeDrops bigint=NULL AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @lock int,@now datetime2(7)=SYSUTCDATETIME(),@today date=CONVERT(date,SYSUTCDATETIME());
        EXEC @lock=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
        IF @lock<0 THROW 52002,'Managed wallet lock unavailable.',1;
        IF @Action='Claim'
        BEGIN
            SET @OperationId=NULL;
            UPDATE managed.Operation SET State='Refused'
                WHERE State IN('Queued','Leased') AND (CreatedUtc<DATEADD(minute,-10,@now) OR (State='Leased' AND LeaseUtc<=@now AND Claims>=3));
            INSERT managed.Receipt
                SELECT OperationId,'Unknown',NULL,@now FROM managed.Operation WHERE State='Dispatch' AND LeaseUtc<=@now;
            UPDATE managed.Operation SET State='Awaiting' WHERE State='Dispatch' AND LeaseUtc<=@now;
            UPDATE managed.Operation SET State=CASE WHEN Passes<2 THEN 'Awaiting' ELSE 'Unresolved' END
                WHERE State='Observing' AND LeaseUtc<=@now;
            SELECT TOP(1) @OperationId=OperationId FROM managed.Operation WHERE
                (State='Queued' OR (State='Leased' AND LeaseUtc<=@now)) AND (Kind='Create' OR Epoch=@Epoch)
                OR State='Awaiting' AND Epoch=@Epoch
                ORDER BY CreatedUtc,OperationId;
            UPDATE managed.Operation SET State=CASE State WHEN 'Awaiting' THEN 'Observing' ELSE 'Leased' END,Fence=Fence+1,
                LeaseUtc=DATEADD(second,130,@now),Claims=Claims+CASE State WHEN 'Awaiting' THEN 0 ELSE 1 END,
                Passes=Passes+CASE State WHEN 'Awaiting' THEN 1 ELSE 0 END
                WHERE OperationId=@OperationId;
            SELECT OperationId,WalletId,OwnerId,CASE State WHEN 'Observing' THEN 'Observe' ELSE Kind END Kind,Fence,Address,Generation,
                AnchorIndex,AnchorHash,CONVERT(varchar(20),AmountDrops) AmountDrops,
                (SELECT TransactionHash FROM managed.Receipt r WHERE r.OperationId=q.OperationId) AcknowledgedHash
                FROM managed.Operation q WHERE OperationId=@OperationId;
            COMMIT;
            RETURN;
        END;
        DECLARE @state varchar(12),@kind varchar(8),@owner nvarchar(64),@stamp nvarchar(256),@label nvarchar(100),
            @wallet uniqueidentifier,@version bigint,@destination varchar(35),@jobGeneration varchar(64),@jobEpoch uniqueidentifier,
            @head bigint,@pass tinyint,@ownerLock nvarchar(255);
        SELECT @state=State,@kind=Kind,@owner=OwnerId,@stamp=Stamp,@label=Label,@wallet=WalletId,@version=Version,
            @destination=Address,@jobGeneration=Generation,@jobEpoch=Epoch,@head=AnchorIndex,@pass=Passes
            FROM managed.Operation WHERE OperationId=@OperationId AND Fence=@Fence AND LeaseUtc>@now;
        IF @state IS NULL THROW 52002,'Stale managed worker.',1;
        IF @Action IN('Commit','Permit')
        BEGIN
            EXEC portfolio.Authorize @owner,@stamp,1;
            SET @ownerLock=N'AvklarePortfolio:'+@owner;
            EXEC @lock=sys.sp_getapplock @Resource=@ownerLock,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            IF @lock<0 THROW 52002,'Managed wallet owner lock unavailable.',1;
        END;
        IF @Action='Commit' AND @state='Leased' AND @kind='Create'
        BEGIN
            IF @Address IS NULL OR portfolio.ClassicAddress(@Address)<>1 OR @Envelope IS NULL OR
                DATALENGTH(@Envelope) NOT BETWEEN 45 AND 93 OR SUBSTRING(@Envelope,1,1)<>0x01
                OR (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@owner)>=(SELECT RetainedWalletLimit FROM portfolio.Policy WHERE PolicyId=1)
                THROW 52002,'Invalid managed wallet commit.',1;
            INSERT portfolio.Wallet VALUES(@wallet,@owner,'XRPL','Testnet',@Address,@label,'Pending',1,@today,N'[]','Unestablished');
            INSERT portfolio.Revision VALUES(@wallet,1,@today,N'[]',@owner,@now,'Register');
            INSERT managed.Wallet VALUES(@wallet,@Envelope,@now);
            UPDATE managed.Operation SET State='Done',Address=@Address,Version=1 WHERE OperationId=@OperationId;
        END
        ELSE IF @Action='Permit' AND @state='Leased' AND @kind='Fund'
        BEGIN
            IF @Epoch IS NULL OR @Generation IS NULL OR @Epoch<>@jobEpoch OR @Generation COLLATE Latin1_General_100_BIN2<>@jobGeneration
               OR @AnchorIndex IS NULL OR @AnchorIndex NOT BETWEEN 2 AND 4294967295 OR @AnchorHash IS NULL OR DATALENGTH(@AnchorHash)<>64
               OR @AnchorHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'
               OR NOT EXISTS(SELECT 1 FROM portfolio.Wallet w JOIN managed.Wallet m ON m.WalletId=w.WalletId CROSS JOIN managed.Policy p
                   JOIN managed.Operation q ON q.OperationId=@OperationId
                   WHERE w.WalletId=@wallet AND w.OwnerId=@owner AND w.Address=@destination AND w.Version=@version AND w.State='Pending'
                     AND p.Id=1 AND p.Generation=@jobGeneration AND p.FundingEpoch=@Epoch AND p.AmountDrops=q.AmountDrops
                     AND m.CreatedUtc>=p.WalletFloorUtc)
               OR EXISTS(SELECT 1 FROM managed.Operation WHERE OwnerId=@owner AND DispatchedUtc>=@today)
               OR (SELECT COUNT(*) FROM managed.Operation WHERE DispatchedUtc>=@today)>=10
               THROW 52002,'Managed dispatch refused.',1;
            UPDATE managed.Operation SET State='Dispatch',DispatchedUtc=@now,AnchorIndex=@AnchorIndex,AnchorHash=@AnchorHash,
                LeaseUtc=DATEADD(second,15,@now) WHERE OperationId=@OperationId;
        END
        ELSE IF @Action='Receipt' AND @state='Dispatch'
        BEGIN
            IF @Outcome IS NULL OR @Outcome NOT IN('Acknowledged','Unknown') OR
               (@TransactionHash IS NOT NULL AND (@Outcome<>'Acknowledged' OR DATALENGTH(@TransactionHash)<>64 OR
                @TransactionHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'))
                THROW 52002,'Invalid funding receipt.',1;
            INSERT managed.Receipt VALUES(@OperationId,@Outcome,@TransactionHash,@now);
            UPDATE managed.Operation SET State='Awaiting' WHERE OperationId=@OperationId;
        END
        ELSE IF @Action='Observe' AND @state='Observing'
        BEGIN
            IF @Outcome IS NULL OR @Outcome NOT IN('Observed','Attributable','Unresolved') OR
                (@Outcome='Unresolved' AND COALESCE(@TransactionHash,@LedgerHash,@Address,@Sender,
                    CONVERT(varchar(20),@LedgerIndex),CONVERT(varchar(20),@DeliveredDrops),CONVERT(varchar(20),@FeeDrops)) IS NOT NULL) OR
                (@Outcome<>'Unresolved' AND (@Generation IS NULL OR @Generation COLLATE Latin1_General_100_BIN2<>@jobGeneration
                 OR @Address IS NULL OR @Address COLLATE Latin1_General_100_BIN2<>@destination OR @Sender IS NULL
                 OR @Sender COLLATE Latin1_General_100_BIN2=@destination OR portfolio.ClassicAddress(@Sender)<>1
                 OR @LedgerIndex IS NULL OR @LedgerIndex<=@head OR @LedgerIndex>4294967295 OR @DeliveredDrops IS NULL
                 OR @DeliveredDrops NOT BETWEEN 1 AND 100000000000000000 OR @FeeDrops IS NULL OR @FeeDrops NOT BETWEEN 0 AND 100000000000000000
                 OR @TransactionHash IS NULL OR DATALENGTH(@TransactionHash)<>64 OR @TransactionHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'
                 OR @LedgerHash IS NULL OR DATALENGTH(@LedgerHash)<>64 OR @LedgerHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'
                 OR (@Outcome='Attributable' AND NOT EXISTS(SELECT 1 FROM managed.Receipt
                         WHERE OperationId=@OperationId AND TransactionHash=@TransactionHash COLLATE Latin1_General_100_BIN2))))
                THROW 52002,'Invalid funding observation.',1;
            DECLARE @evidence nvarchar(max)=(SELECT @OperationId OperationId,@pass Pass,@jobGeneration Generation,@head AnchorIndex,
                @Outcome Outcome,@TransactionHash TransactionHash,@LedgerHash LedgerHash,@LedgerIndex LedgerIndex,@Address Destination,
                @Sender Sender,@DeliveredDrops DeliveredDrops,@FeeDrops FeeDrops FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES);
            INSERT managed.Observation VALUES(@OperationId,@pass,@Outcome,@TransactionHash,@LedgerHash,@LedgerIndex,
                @Address,@Sender,@DeliveredDrops,@FeeDrops,HASHBYTES('SHA2_256',@evidence),@now);
            UPDATE managed.Operation SET State=CASE WHEN @Outcome='Attributable' THEN 'Done' WHEN @pass<2 THEN 'Awaiting' ELSE 'Unresolved' END
                WHERE OperationId=@OperationId;
        END
        ELSE IF @Action='Refuse' AND @state='Leased'
            UPDATE managed.Operation SET State='Refused' WHERE OperationId=@OperationId;
        ELSE THROW 52002,'Invalid managed transition.',1;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
CREATE PROCEDURE managed.ConfigureFunding
    @Generation varchar(128)=NULL,@Epoch uniqueidentifier=NULL,@AmountDrops bigint=NULL,@Restored bit=0 AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        DECLARE @lock int,@now datetime2(7)=SYSUTCDATETIME();
        EXEC @lock=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
        IF @lock<0 THROW 52002,'Managed wallet lock unavailable.',1;
        IF @Restored IS NULL OR (@Restored=1 AND COALESCE(@Generation,CONVERT(varchar(36),@Epoch),CONVERT(varchar(20),@AmountDrops)) IS NOT NULL)
            OR (@Generation IS NOT NULL AND (DATALENGTH(@Generation) NOT BETWEEN 1 AND 64 OR
                @Generation COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Za-z0-9_-]%'))
            THROW 52002,'Invalid funding configuration.',1;
        IF @Restored=1
        BEGIN
            INSERT managed.Receipt
                SELECT OperationId,'Unknown',NULL,@now FROM managed.Operation WHERE State='Dispatch';
            UPDATE managed.Operation SET State='Quarantined',Fence=Fence+1,LeaseUtc=NULL
                WHERE Kind='Fund' AND State IN('Queued','Leased','Dispatch','Awaiting','Observing','Unresolved');
        END;
        UPDATE managed.Policy SET Generation=@Generation,FundingEpoch=@Epoch,AmountDrops=@AmountDrops,
            WalletFloorUtc=CASE WHEN @Restored=1 THEN @now ELSE WalletFloorUtc END WHERE Id=1;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
GRANT EXECUTE ON managed.Owner TO AvklareManagedRuntime;
GRANT EXECUTE ON managed.Work TO AvklareManagedRuntime;
GRANT VIEW DEFINITION ON SCHEMA::managed TO AvklareManagedRuntime;
GO
GRANT SELECT ON dbo.AvklareDeploymentRelease TO AvklareManagedRuntime;
