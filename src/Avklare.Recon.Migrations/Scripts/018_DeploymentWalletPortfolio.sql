SET NOCOUNT ON;
IF CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentServer'))
 OR DB_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentDatabase'))
 OR USER_NAME()<>CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentPrincipal'))
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentStream'))<>N'avklare-curated-v1'
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'AvklareDeploymentOperation'))<>N'Upgrade'
 THROW 51800,'Unexpected portfolio deployment authorization.',1;
GO
CREATE SCHEMA portfolio AUTHORIZATION dbo;
GO
CREATE ROLE AvklarePortfolioRuntime AUTHORIZATION dbo;
CREATE TABLE portfolio.Policy(
    PolicyId int NOT NULL PRIMARY KEY CHECK(PolicyId=1), Mode varchar(12) NOT NULL CHECK(Mode IN('HostedDemo','SelfHosted')),
    WalletLimit int NOT NULL CHECK(WalletLimit BETWEEN 1 AND 1000), RetainedWalletLimit int NOT NULL CHECK(RetainedWalletLimit BETWEEN 1 AND 10000),
    DailyCreationLimit int NOT NULL CHECK(DailyCreationLimit BETWEEN 1 AND 10000), DailyRevisionLimit int NOT NULL CHECK(DailyRevisionLimit BETWEEN 1 AND 10000),
    RetainedOperationLimit int NOT NULL CHECK(RetainedOperationLimit BETWEEN 1 AND 100000), LookbackDays int NOT NULL CHECK(LookbackDays BETWEEN 0 AND 36500));
INSERT portfolio.Policy VALUES(1,'HostedDemo',3,30,10,50,300,7);
CREATE TABLE portfolio.Wallet(
    WalletId uniqueidentifier NOT NULL PRIMARY KEY, OwnerId nvarchar(64) NOT NULL,
    Source varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CHECK(Source='XRPL'),
    Network varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CHECK(Network='Testnet'),
    Address varchar(35) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Label nvarchar(100) NOT NULL CHECK(LEN(Label)>0), State varchar(7) NOT NULL CHECK(State IN('Pending','Retired')),
    Version bigint NOT NULL CHECK(Version>0), OpeningDate date NOT NULL, Balances nvarchar(max) NOT NULL CHECK(ISJSON(Balances)=1 AND DATALENGTH(Balances)<=16384),
    BoundaryStatus varchar(16) NOT NULL CHECK(BoundaryStatus='Unestablished'),
    CONSTRAINT FK_PortfolioOwner FOREIGN KEY(OwnerId) REFERENCES [identity].AspNetUsers(Id),
    CONSTRAINT UQ_PortfolioAddress UNIQUE(OwnerId,Source,Network,Address));
CREATE TABLE portfolio.Revision(
    WalletId uniqueidentifier NOT NULL, Version bigint NOT NULL, OpeningDate date NOT NULL, Balances nvarchar(max) NOT NULL,
    ActorId nvarchar(64) NOT NULL, OccurredAtUtc datetime2 NOT NULL, Action varchar(12) NOT NULL,
    CONSTRAINT PK_PortfolioRevision PRIMARY KEY(WalletId,Version),
    CONSTRAINT FK_PortfolioRevisionWallet FOREIGN KEY(WalletId) REFERENCES portfolio.Wallet(WalletId),
    CONSTRAINT FK_PortfolioRevisionActor FOREIGN KEY(ActorId) REFERENCES [identity].AspNetUsers(Id));
CREATE TABLE portfolio.Receipt(
    OwnerId nvarchar(64) NOT NULL, OperationId uniqueidentifier NOT NULL, RequestHash binary(32) NOT NULL,
    WalletId uniqueidentifier NOT NULL, Result nvarchar(max) NOT NULL, OccurredAtUtc datetime2 NOT NULL, Action varchar(12) NOT NULL,
    CONSTRAINT PK_PortfolioReceipt PRIMARY KEY(OwnerId,OperationId),
    CONSTRAINT FK_PortfolioReceiptOwner FOREIGN KEY(OwnerId) REFERENCES [identity].AspNetUsers(Id),
    CONSTRAINT FK_PortfolioReceiptWallet FOREIGN KEY(WalletId) REFERENCES portfolio.Wallet(WalletId));
CREATE TABLE portfolio.Sample(SampleId uniqueidentifier NOT NULL PRIMARY KEY,Label nvarchar(100) NOT NULL,Description nvarchar(500) NOT NULL);
INSERT portfolio.Sample VALUES('16000000-0000-0000-0000-000000000001',N'Illustrative wallet',N'Curated educational sample. No ledger account, opening evidence, history completeness or financial eligibility is asserted.');
GO
CREATE FUNCTION portfolio.ClassicAddress(@address varchar(100)) RETURNS bit AS
BEGIN
    DECLARE @alphabet varchar(58)='rpshnaf39wBUDNEGHJKLM4PQRST7VWXYZ2bcdeCg65jkm8oFqi1tuvAxyz';
    IF DATALENGTH(@address) NOT BETWEEN 25 AND 35 OR LEFT(@address,1) COLLATE Latin1_General_100_BIN2<>'r' RETURN 0;
    DECLARE @bytes varbinary(25)=CONVERT(binary(25),0),@i int=1,@j int,@carry int,@n int,@digit int,@zeros int=0;
    WHILE @i<=DATALENGTH(@address)
    BEGIN
        SET @digit=CHARINDEX(SUBSTRING(@address,@i,1) COLLATE Latin1_General_100_BIN2,@alphabet COLLATE Latin1_General_100_BIN2)-1;
        IF @digit<0 RETURN 0;
        IF @i=@zeros+1 AND @digit=0 SET @zeros+=1;
        SET @carry=@digit; SET @j=25;
        WHILE @j>0
        BEGIN
            SET @n=CONVERT(int,SUBSTRING(@bytes,@j,1))*58+@carry;
            SET @bytes=SUBSTRING(@bytes,1,@j-1)+CONVERT(binary(1),@n%256)+SUBSTRING(@bytes,@j+1,25-@j);
            SET @carry=@n/256; SET @j-=1;
        END;
        IF @carry<>0 RETURN 0;
        SET @i+=1;
    END;
    SET @i=1;
    WHILE @i<=25 AND SUBSTRING(@bytes,@i,1)=0x00 SET @i+=1;
    IF @zeros<>@i-1 OR SUBSTRING(@bytes,1,1)<>0x00 RETURN 0;
    IF SUBSTRING(@bytes,22,4)<>SUBSTRING(HASHBYTES('SHA2_256',HASHBYTES('SHA2_256',SUBSTRING(@bytes,1,21))),1,4) RETURN 0;
    RETURN 1;
END;
GO
CREATE FUNCTION portfolio.CanonicalQuantity(@value varchar(300),@native bit) RETURNS bit AS
BEGIN
    IF @value IS NULL OR DATALENGTH(@value) NOT BETWEEN 1 AND 260 RETURN 0;
    IF @value='0' RETURN 1;
    IF LEFT(@value,1)='-' BEGIN IF @native=1 RETURN 0; SET @value=SUBSTRING(@value,2,300); END;
    IF @value='' OR @value COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9.]%' RETURN 0;
    DECLARE @dot int=CHARINDEX('.',@value),@whole varchar(300)=@value,@fraction varchar(300)='';
    IF @dot>0 BEGIN SET @whole=LEFT(@value,@dot-1); SET @fraction=SUBSTRING(@value,@dot+1,300);
        IF @native=1 OR @fraction='' OR RIGHT(@fraction,1)='0' OR LEN(@fraction)>128 OR CHARINDEX('.',@fraction)>0 RETURN 0; END;
    IF @whole='' OR LEN(@whole)>128 OR (LEN(@whole)>1 AND LEFT(@whole,1)='0') OR @value='0' RETURN 0;
    RETURN 1;
END;
GO
CREATE PROCEDURE portfolio.Authorize @ActorId nvarchar(64),@SessionStamp nvarchar(256),@Write bit AS
BEGIN
    SET NOCOUNT ON;
    IF @@TRANCOUNT=0 THROW 51801,'Portfolio transaction required.',1;
    DECLARE @lock int;
    EXEC @lock=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51801,'Portfolio authorization unavailable.',1;
    IF NOT EXISTS(SELECT 1 FROM [identity].AspNetUsers u JOIN [identity].AspNetUserRoles ur ON ur.UserId=u.Id
        JOIN [identity].AspNetRoles r ON r.Id=ur.RoleId WHERE u.Id=@ActorId AND u.IsActive=1
        AND u.SecurityStamp COLLATE Latin1_General_100_BIN2=@SessionStamp COLLATE Latin1_General_100_BIN2
        AND r.Name IN('Administrator','Accountant','Viewer') AND (@Write=0 OR r.Name IN('Administrator','Accountant')))
        THROW 51802,'Portfolio request refused.',1;
END;
GO
CREATE PROCEDURE portfolio.ReadPortfolio @ActorId nvarchar(64),@SessionStamp nvarchar(256),@Kind varchar(12)='Wallets',@WalletId uniqueidentifier=NULL AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        EXEC portfolio.Authorize @ActorId,@SessionStamp,0;
        IF @Kind='Wallets' SELECT WalletId,Address,Label,State,Version,CONVERT(datetime2,OpeningDate) OpeningDate,Balances,BoundaryStatus
            FROM portfolio.Wallet WHERE OwnerId=@ActorId AND (@WalletId IS NULL OR WalletId=@WalletId) ORDER BY Label,WalletId;
        ELSE IF @Kind='Revisions' SELECT r.WalletId,r.Version,CONVERT(datetime2,r.OpeningDate) OpeningDate,r.Balances,r.ActorId,r.OccurredAtUtc,r.Action
            FROM portfolio.Revision r JOIN portfolio.Wallet w ON w.WalletId=r.WalletId WHERE w.OwnerId=@ActorId AND w.WalletId=@WalletId ORDER BY r.Version;
        ELSE IF @Kind='Samples' SELECT SampleId,Label,Description FROM portfolio.Sample ORDER BY SampleId;
        ELSE THROW 51802,'Portfolio request refused.',1;
        COMMIT;
    END TRY BEGIN CATCH IF @@TRANCOUNT>0 ROLLBACK; THROW; END CATCH;
END;
GO
CREATE PROCEDURE portfolio.Mutate
    @ActorId nvarchar(64),@SessionStamp nvarchar(256),@OperationId uniqueidentifier,@Action varchar(20),
    @WalletId uniqueidentifier,@ExpectedVersion bigint,@Address varchar(100),@Label nvarchar(200),@OpeningDate datetime2,@Balances nvarchar(max) AS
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
            OR @Address IS NULL OR portfolio.ClassicAddress(@Address)<>1
            OR @Balances IS NULL OR ISJSON(@Balances)<>1 OR LEFT(@Balances,1)<>'[' OR DATALENGTH(@Balances)>16384
            THROW 51803,'Invalid portfolio declaration.',1;
        DECLARE @assets TABLE(Currency nvarchar(100),Issuer nvarchar(100),Quantity nvarchar(400));
        IF (SELECT COUNT(*) FROM OPENJSON(@Balances))>16 THROW 51803,'Invalid portfolio declaration.',1;
        IF EXISTS(SELECT 1 FROM OPENJSON(@Balances) WHERE type<>5) THROW 51803,'Invalid portfolio declaration.',1;
        IF EXISTS(SELECT 1 FROM OPENJSON(@Balances) a CROSS APPLY OPENJSON(a.value) p WHERE p.[key] NOT IN('Currency','Issuer','Quantity') OR
            (p.[key] IN('Currency','Quantity') AND p.type<>1) OR (p.[key]='Issuer' AND p.type NOT IN(0,1)))
            THROW 51803,'Invalid portfolio declaration.',1;
        IF EXISTS(SELECT 1 FROM OPENJSON(@Balances) a CROSS APPLY OPENJSON(a.value) p GROUP BY a.[key],p.[key] HAVING COUNT(*)>1)
            THROW 51803,'Invalid portfolio declaration.',1;
        INSERT @assets SELECT Currency,Issuer,Quantity FROM OPENJSON(@Balances) WITH(Currency nvarchar(100),Issuer nvarchar(100),Quantity nvarchar(400));
        IF EXISTS(SELECT 1 FROM @assets WHERE Currency IS NULL OR Quantity IS NULL OR DATALENGTH(Quantity)>520 OR
            portfolio.CanonicalQuantity(CONVERT(varchar(300),Quantity),CASE WHEN Currency COLLATE Latin1_General_100_BIN2='XRP' AND Issuer IS NULL THEN 1 ELSE 0 END)<>1 OR
            Quantity COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9.\-]%' ESCAPE '\' OR
            NOT ((Currency COLLATE Latin1_General_100_BIN2='XRP' AND Issuer IS NULL) OR
                (Issuer IS NOT NULL AND portfolio.ClassicAddress(CONVERT(varchar(100),Issuer))=1 AND DATALENGTH(Issuer)=LEN(CONVERT(varchar(100),Issuer))*2 AND
                 ((LEN(Currency)=3 AND Currency COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^A-Z0-9]%' AND Currency COLLATE Latin1_General_100_BIN2<>'XRP') OR
                  (LEN(Currency)=40 AND Currency COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9A-F]%' AND LEFT(Currency,2)<>'00')))))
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
GO
GRANT EXECUTE ON portfolio.ReadPortfolio TO AvklarePortfolioRuntime;
GRANT EXECUTE ON portfolio.Mutate TO AvklarePortfolioRuntime;
GRANT VIEW DEFINITION ON SCHEMA::portfolio TO AvklarePortfolioRuntime;
