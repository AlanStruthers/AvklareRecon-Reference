SET NOCOUNT ON;
IF SESSION_CONTEXT(N'AvklareDeploymentServer') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentDatabase') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentPrincipal') IS NULL OR SESSION_CONTEXT(N'AvklareDeploymentStream') IS NULL
 OR SESSION_CONTEXT(N'AvklareDeploymentOperation') IS NULL
 OR CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentServer'))
 OR DB_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentDatabase'))
 OR USER_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentPrincipal'))
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentStream'))<>N'avklare-curated-v1'
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentOperation'))<>N'Upgrade'
 THROW 51800,'Unexpected portfolio corrective deployment authorization.',1;
GO
-- Append-only shape correction; retain 018/019 and their receipts.
ALTER PROCEDURE portfolio.Mutate
    @ActorId nvarchar(64),@SessionStamp nvarchar(256),@OperationId uniqueidentifier,@Action varchar(20),
    @WalletId uniqueidentifier,@ExpectedVersion bigint,@Address nvarchar(100),@Label nvarchar(200),@OpeningDate datetime2,@Balances nvarchar(max) AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        EXEC portfolio.Authorize @ActorId,@SessionStamp,1;
        DECLARE @lock int,@resource nvarchar(255)=N'AvklarePortfolio:'+@ActorId;
        EXEC @lock=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
        IF @lock<0 THROW 51801,'Portfolio request unavailable.',1;
        IF @Action NOT IN('Register','Revise','Retire','Reactivate') OR @Action IS NULL OR @OperationId IS NULL OR @OperationId=CONVERT(uniqueidentifier,0x0)
            OR @WalletId IS NULL OR @WalletId=CONVERT(uniqueidentifier,0x0) OR @ExpectedVersion IS NULL
            OR @Label IS NULL OR LEN(@Label) NOT BETWEEN 1 AND 100 OR DATALENGTH(@Label)>200
            OR @OpeningDate IS NULL OR @OpeningDate<>CONVERT(datetime2,CONVERT(date,@OpeningDate))
            OR @Address IS NULL OR @Address COLLATE Latin1_General_100_BIN2 LIKE N'%[^rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz]%' OR portfolio.ClassicAddress(CONVERT(varchar(100),@Address))<>1
            OR @Balances IS NULL OR ISJSON(@Balances)<>1 OR LEFT(@Balances,1)<>'[' OR DATALENGTH(@Balances)>16384
            THROW 51803,'Invalid portfolio declaration.',1;
        -- Validate the complete decoded JSON object before projecting values. SQL NULL
        -- must never stand in for an omitted Issuer property.
        IF (SELECT COUNT(*) FROM OPENJSON(@Balances))>16 THROW 51803,'Invalid portfolio declaration.',1;
        IF EXISTS(SELECT 1 FROM OPENJSON(@Balances) WHERE type<>5) THROW 51803,'Invalid portfolio declaration.',1;
        DECLARE @properties TABLE(AssetIndex int NOT NULL,PropertyName nvarchar(4000) COLLATE Latin1_General_100_BIN2 NOT NULL,
            JsonType int NOT NULL,JsonValue nvarchar(max));
        INSERT @properties SELECT CONVERT(int,a.[key]),p.[key],p.type,p.value
            FROM OPENJSON(@Balances) a CROSS APPLY OPENJSON(a.value) p;
        IF EXISTS(SELECT 1 FROM OPENJSON(@Balances) a LEFT JOIN @properties p ON p.AssetIndex=CONVERT(int,a.[key])
            GROUP BY a.[key] HAVING COUNT(p.PropertyName)<>3 OR
             SUM(CASE WHEN DATALENGTH(p.PropertyName)=16 AND p.PropertyName=N'Currency' AND p.JsonType=1 THEN 1 ELSE 0 END)<>1 OR
             SUM(CASE WHEN DATALENGTH(p.PropertyName)=12 AND p.PropertyName=N'Issuer' AND p.JsonType IN(0,1) THEN 1 ELSE 0 END)<>1 OR
             SUM(CASE WHEN DATALENGTH(p.PropertyName)=16 AND p.PropertyName=N'Quantity' AND p.JsonType=1 THEN 1 ELSE 0 END)<>1)
            THROW 51803,'Invalid portfolio declaration.',1;
        DECLARE @assets TABLE(Currency nvarchar(max) COLLATE Latin1_General_100_BIN2,Issuer nvarchar(max) COLLATE Latin1_General_100_BIN2,
            Quantity nvarchar(max) COLLATE Latin1_General_100_BIN2);
        INSERT @assets SELECT MAX(CASE WHEN PropertyName=N'Currency' THEN JsonValue END),
            MAX(CASE WHEN PropertyName=N'Issuer' THEN JsonValue END),MAX(CASE WHEN PropertyName=N'Quantity' THEN JsonValue END)
            FROM @properties GROUP BY AssetIndex;
        IF EXISTS(SELECT 1 FROM @assets WHERE Currency IS NULL OR Quantity IS NULL OR DATALENGTH(Currency) NOT IN(6,80)
            OR DATALENGTH(Quantity) NOT BETWEEN 2 AND 520 OR (Issuer IS NOT NULL AND DATALENGTH(Issuer) NOT BETWEEN 50 AND 70))
            THROW 51803,'Invalid portfolio declaration.',1;
        -- Inspect UTF-16 code units before any varchar conversion. This admits only
        -- ASCII digits, minus and decimal point, independent of database collation.
        -- CanonicalQuantity subsequently enforces their order, scale and native rules.
        DECLARE @position int=1,@quantityLength int=(SELECT MAX(DATALENGTH(Quantity)/2) FROM @assets);
        WHILE @position<=@quantityLength
        BEGIN
            IF EXISTS(SELECT 1 FROM @assets CROSS APPLY(VALUES(UNICODE(SUBSTRING(Quantity COLLATE Latin1_General_100_BIN2,@position,1)))) code(Value)
                WHERE @position<=DATALENGTH(Quantity)/2 AND NOT(code.Value BETWEEN 48 AND 57 OR code.Value IN(45,46)))
                THROW 51803,'Invalid portfolio declaration.',1;
            SET @position+=1;
        END;
        IF EXISTS(SELECT 1 FROM @assets WHERE Currency IS NULL OR Quantity IS NULL OR DATALENGTH(Quantity)>520 OR
            portfolio.CanonicalQuantity(CONVERT(varchar(300),Quantity),CASE WHEN Currency COLLATE Latin1_General_100_BIN2='XRP' AND Issuer IS NULL THEN 1 ELSE 0 END)<>1 OR
            NOT ((DATALENGTH(Currency)=6 AND Currency COLLATE Latin1_General_100_BIN2='XRP' AND Issuer IS NULL) OR
                (Issuer IS NOT NULL AND Issuer COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz]%' AND portfolio.ClassicAddress(CONVERT(varchar(100),Issuer))=1 AND DATALENGTH(Issuer)=LEN(CONVERT(varchar(100),Issuer))*2 AND
                 ((DATALENGTH(Currency)=6 AND Currency COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^A-Z0-9]%' AND Currency COLLATE Latin1_General_100_BIN2<>'XRP') OR
                  (DATALENGTH(Currency)=80 AND Currency COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9A-F]%' AND LEFT(Currency,2)<>'00')))))
            THROW 51803,'Invalid portfolio declaration.',1;
        IF EXISTS(SELECT 1 FROM @assets GROUP BY Currency COLLATE Latin1_General_100_BIN2,Issuer COLLATE Latin1_General_100_BIN2 HAVING COUNT(*)>1)
            THROW 51803,'Duplicate asset identity.',1;
        DECLARE @request nvarchar(max)=(SELECT @Action Action,@WalletId WalletId,@ExpectedVersion ExpectedVersion,@Address Address,@Label Label,@OpeningDate OpeningDate,@Balances Balances FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES);
        DECLARE @hash binary(32)=HASHBYTES('SHA2_256',@request),@prior binary(32),@result nvarchar(max);
        SELECT @prior=RequestHash,@result=Result FROM portfolio.Receipt WHERE OwnerId=@ActorId AND OperationId=@OperationId;
        IF @prior IS NOT NULL BEGIN
            IF @prior<>@hash THROW 51804,'Conflicting operation retry.',1;
            COMMIT; SELECT @result Result; RETURN;
        END;
        DECLARE @mode varchar(12),@limit int,@retained int,@dailyCreate int,@dailyRevision int,@operations int,@days int;
        SELECT @mode=Mode,@limit=WalletLimit,@retained=RetainedWalletLimit,@dailyCreate=DailyCreationLimit,@dailyRevision=DailyRevisionLimit,@operations=RetainedOperationLimit,@days=LookbackDays
            FROM portfolio.Policy WITH(HOLDLOCK) WHERE PolicyId=1;
        IF @mode IS NULL THROW 51801,'Portfolio policy unavailable.',1;
        DECLARE @now datetime2=SYSUTCDATETIME(),@today date=CONVERT(date,SYSUTCDATETIME()),@version bigint,@state varchar(7),@date date;
        SELECT @version=Version,@state=State,@date=OpeningDate FROM portfolio.Wallet WITH(UPDLOCK,HOLDLOCK) WHERE WalletId=@WalletId AND OwnerId=@ActorId;
        IF @Action='Register' BEGIN
            IF @version IS NOT NULL OR @ExpectedVersion<>0 OR EXISTS(SELECT 1 FROM portfolio.Wallet WHERE OwnerId=@ActorId AND Address=@Address)
                OR EXISTS(SELECT 1 FROM portfolio.Wallet WHERE WalletId=@WalletId) THROW 51805,'Portfolio request refused.',1;
        END ELSE IF @version IS NULL THROW 51805,'Portfolio request refused.',1;
        ELSE IF @version<>@ExpectedVersion THROW 51806,'Portfolio changed; reload before retrying.',1;
        IF @Action<>'Register' AND EXISTS(SELECT 1 FROM portfolio.Wallet WHERE WalletId=@WalletId AND (Address<>@Address COLLATE Latin1_General_100_BIN2))
            THROW 51803,'Wallet address is immutable.',1;
        IF @Action IN('Retire','Reactivate') AND EXISTS(SELECT 1 FROM portfolio.Wallet WHERE WalletId=@WalletId AND (OpeningDate<>@OpeningDate OR Balances COLLATE Latin1_General_100_BIN2<>@Balances COLLATE Latin1_General_100_BIN2 OR Label<>@Label))
            THROW 51803,'Lifecycle action cannot revise declarations.',1;
        IF (@Action IN('Revise','Retire') AND @state='Retired') OR (@Action='Reactivate' AND @state<>'Retired')
            THROW 51805,'Portfolio request refused.',1;
        IF (@Action='Register' OR @Action='Revise' AND @date<>CONVERT(date,@OpeningDate)) AND
            (@OpeningDate>CONVERT(datetime2,@today) OR (@mode='HostedDemo' AND @OpeningDate<DATEADD(day,-@days,CONVERT(datetime2,@today))))
            THROW 51803,'Opening date is outside installation policy.',1;
        IF @Action IN('Register','Reactivate') AND (SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@ActorId AND State<>'Retired')>=@limit
            THROW 51807,'Portfolio capacity reached.',1;
        IF @Action='Register' AND ((SELECT COUNT(*) FROM portfolio.Wallet WHERE OwnerId=@ActorId)>=@retained OR
            (SELECT COUNT(*) FROM portfolio.Receipt WHERE OwnerId=@ActorId AND Action='Register' AND OccurredAtUtc>=@today)>=@dailyCreate)
            THROW 51807,'Portfolio capacity reached.',1;
        IF (SELECT COUNT(*) FROM portfolio.Receipt WHERE OwnerId=@ActorId)>=@operations OR
            (SELECT COUNT(*) FROM portfolio.Receipt WHERE OwnerId=@ActorId AND OccurredAtUtc>=@today)>=@dailyRevision
            THROW 51807,'Portfolio revision capacity reached.',1;
        IF @Action='Register'
            INSERT portfolio.Wallet VALUES(@WalletId,@ActorId,'XRPL','Testnet',@Address,@Label,'Pending',1,@OpeningDate,@Balances,'Unestablished');
        ELSE UPDATE portfolio.Wallet SET Label=@Label,OpeningDate=@OpeningDate,Balances=@Balances,Version=Version+1,
            State=CASE @Action WHEN 'Retire' THEN 'Retired' WHEN 'Reactivate' THEN 'Pending' ELSE State END WHERE WalletId=@WalletId AND OwnerId=@ActorId;
        INSERT portfolio.Revision SELECT WalletId,Version,OpeningDate,Balances,@ActorId,@now,@Action FROM portfolio.Wallet WHERE WalletId=@WalletId AND OwnerId=@ActorId;
        SELECT @result=(SELECT WalletId,Address,Label,State,Version,CONVERT(datetime2,OpeningDate) OpeningDate,Balances,BoundaryStatus FROM portfolio.Wallet WHERE WalletId=@WalletId AND OwnerId=@ActorId FOR JSON PATH,WITHOUT_ARRAY_WRAPPER);
        INSERT portfolio.Receipt VALUES(@ActorId,@OperationId,@hash,@WalletId,@result,@now,@Action);
        COMMIT; SELECT @result Result;
    END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK; THROW; END CATCH;
END;
