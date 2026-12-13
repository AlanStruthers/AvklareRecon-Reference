SET NOCOUNT ON;
IF NOT ((CONVERT(sysname,SERVERPROPERTY('ServerName'))=N'ALGIEBA' AND DB_NAME()=N'AvklareRecon_Test')
    OR (ISNULL(CONVERT(sysname,SESSION_CONTEXT(N'AvklareDeploymentServer')),N'')=CONVERT(sysname,SERVERPROPERTY('ServerName'))
        AND ISNULL(CONVERT(sysname,SESSION_CONTEXT(N'AvklareDeploymentDatabase')),N'')=DB_NAME()
        AND ISNULL(CONVERT(sysname,SESSION_CONTEXT(N'AvklareDeploymentPrincipal')),N'')=USER_NAME()
        AND ISNULL(CONVERT(sysname,SESSION_CONTEXT(N'AvklareDeploymentStream')),N'')=N'avklare-curated-v1'
        AND ISNULL(CONVERT(sysname,SESSION_CONTEXT(N'AvklareDeploymentOperation')),N'') IN(N'Initialize',N'Upgrade')))
    THROW 52000,'Unexpected guided demonstration migration target.',1;
GO
CREATE TABLE managed.DemoCapture(
    RunId uniqueidentifier NOT NULL PRIMARY KEY,
    OwnerId nvarchar(64) NOT NULL REFERENCES [identity].AspNetUsers(Id),
    FundingA uniqueidentifier NOT NULL REFERENCES managed.Operation(OperationId),
    FundingB uniqueidentifier NOT NULL REFERENCES managed.Operation(OperationId),
    WalletA uniqueidentifier NOT NULL REFERENCES managed.Wallet(WalletId),
    WalletB uniqueidentifier NOT NULL REFERENCES managed.Wallet(WalletId),
    FundingInputs nvarchar(max) NOT NULL CHECK(ISJSON(FundingInputs)=1 AND DATALENGTH(FundingInputs)<=8192),
    FundingHash binary(32) NOT NULL,
    Capture nvarchar(max) NOT NULL CHECK(ISJSON(Capture)=1 AND LEFT(Capture,1)=N'{' AND DATALENGTH(Capture)<=16384),
    CaptureHash binary(32) NOT NULL,
    RecordedUtc datetime2(7) NOT NULL,
    CHECK(FundingA<>FundingB AND WalletA<>WalletB));
GO
CREATE PROCEDURE managed.GuidedDemo
    @ActorId nvarchar(64), @SessionStamp nvarchar(256), @Action varchar(8),
    @RunId uniqueidentifier=NULL, @FundingA uniqueidentifier=NULL, @FundingB uniqueidentifier=NULL,
    @Epoch uniqueidentifier=NULL, @FundingHash binary(32)=NULL, @Capture nvarchar(max)=NULL AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        IF @Action IS NULL OR @Action NOT IN('Read','Prepare','Seal')
            THROW 52100,'Invalid demonstration request.',1;
        DECLARE @write bit=CASE WHEN @Action='Read' THEN 0 ELSE 1 END;
        EXEC portfolio.Authorize @ActorId,@SessionStamp,@write;
        IF @Action='Read'
        BEGIN
            SELECT TOP(30) RunId,FundingA,FundingB,FundingInputs,FundingHash,Capture,CaptureHash,RecordedUtc
            FROM managed.DemoCapture WHERE OwnerId=@ActorId AND (@RunId IS NULL OR RunId=@RunId)
            ORDER BY RecordedUtc DESC,RunId;
            COMMIT;
            RETURN;
        END;
        IF @RunId IS NULL OR @RunId=CONVERT(uniqueidentifier,0x0) OR @Epoch IS NULL OR
           @FundingA IS NULL OR @FundingB IS NULL OR @FundingA=@FundingB OR
           (@Action='Seal' AND (@FundingHash IS NULL OR @Capture IS NULL OR ISJSON(@Capture)<>1 OR
                                LEFT(@Capture,1)<>N'{' OR DATALENGTH(@Capture)>16384))
            THROW 52100,'Invalid demonstration request.',1;

        IF EXISTS(SELECT 1 FROM managed.DemoCapture WHERE RunId=@RunId)
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM managed.DemoCapture WHERE RunId=@RunId AND OwnerId=@ActorId AND
                FundingA=@FundingA AND FundingB=@FundingB AND TRY_CONVERT(uniqueidentifier,JSON_VALUE(FundingInputs,'$[0].Epoch'))=@Epoch AND
                (@Action='Prepare' OR
                (FundingHash=@FundingHash AND CaptureHash=HASHBYTES('SHA2_256',@Capture))))
                THROW 52101,'Demonstration request conflicts with a retained run.',1;
            SELECT FundingInputs,FundingHash,CONVERT(bit,1) AlreadySealed FROM managed.DemoCapture WHERE RunId=@RunId AND OwnerId=@ActorId;
            COMMIT;
            RETURN;
        END;

        -- Authorization holds the transaction-owned Identity lock before reading owner resources.
        DECLARE @inputs TABLE([Role] char(1),OperationId uniqueidentifier,WalletId uniqueidentifier,Version bigint,
            Address varchar(35),Generation varchar(64),Epoch uniqueidentifier,Pass tinyint,TransactionHash char(64),
            LedgerHash char(64),LedgerIndex bigint,DeliveredDrops bigint,EvidenceHash binary(32));
        INSERT @inputs
        SELECT roles.[Role],q.OperationId,q.WalletId,w.Version,q.Address,q.Generation,q.Epoch,e.Pass,
            e.TransactionHash,e.LedgerHash,e.LedgerIndex,e.DeliveredDrops,e.EvidenceHash
        FROM (VALUES('A',@FundingA),('B',@FundingB)) roles([Role],OperationId)
        JOIN managed.Operation q WITH(UPDLOCK,HOLDLOCK) ON q.OperationId=roles.OperationId
        JOIN portfolio.Wallet w WITH(UPDLOCK,HOLDLOCK) ON w.WalletId=q.WalletId AND w.OwnerId=q.OwnerId
        JOIN managed.Wallet m ON m.WalletId=w.WalletId
        JOIN managed.Receipt r ON r.OperationId=q.OperationId AND r.Outcome='Acknowledged'
        CROSS APPLY(SELECT TOP(1) * FROM managed.Observation o WHERE o.OperationId=q.OperationId ORDER BY o.Pass DESC) e
        CROSS JOIN managed.Policy p WITH(HOLDLOCK)
        WHERE q.OwnerId=@ActorId AND q.Kind='Fund' AND q.State='Done' AND q.Epoch=@Epoch AND
            w.State='Pending' AND w.Source='XRPL' AND w.Network='Testnet' AND w.Version=q.Version AND
            w.Address=q.Address AND p.Id=1 AND p.FundingEpoch=@Epoch AND p.Generation=q.Generation AND
            m.CreatedUtc>=p.WalletFloorUtc AND e.Outcome='Attributable' AND e.TransactionHash=r.TransactionHash AND
            e.Destination=q.Address AND e.DeliveredDrops BETWEEN 10000000 AND 100000000000000000 AND
            NOT EXISTS(SELECT 1 FROM managed.LiveIntent WHERE OperationId=q.OperationId) AND
            NOT EXISTS(SELECT 1 FROM portfolio.Revision WHERE WalletId=w.WalletId AND Action='Retire');

        DECLARE @walletA uniqueidentifier=(SELECT WalletId FROM @inputs WHERE [Role]='A'),
                @walletB uniqueidentifier=(SELECT WalletId FROM @inputs WHERE [Role]='B');
        IF @walletA IS NULL OR @walletB IS NULL OR @walletA=@walletB
            THROW 52102,'Two current managed wallets with attributable offline funding are required.',1;
        IF EXISTS(SELECT 1 FROM managed.DemoCapture WHERE WalletA IN(@walletA,@walletB) OR WalletB IN(@walletA,@walletB))
            THROW 52103,'A selected wallet already belongs to a sealed demonstration.',1;
        IF (SELECT COUNT(*) FROM managed.DemoCapture)>=128 OR
           (SELECT COUNT(*) FROM managed.DemoCapture WHERE OwnerId=@ActorId)>=30
            THROW 52104,'Demonstration evidence capacity reached.',1;
        DECLARE @evidence nvarchar(max)=(SELECT [Role],OperationId,WalletId,Version,Address,Generation,Epoch,Pass,TransactionHash,
            LedgerHash,LedgerIndex,CONVERT(varchar(20),DeliveredDrops) DeliveredDrops,
            CONVERT(varchar(64),EvidenceHash,2) EvidenceHash FROM @inputs ORDER BY [Role] FOR JSON PATH),
            @digest binary(32);
        SET @digest=HASHBYTES('SHA2_256',@evidence);
        IF @Action='Seal'
        BEGIN
            IF @digest<>@FundingHash OR ISNULL(JSON_VALUE(@Capture,'$.contract'),'')<>'guided-xrp-fixture-v1' OR
               ISNULL(JSON_VALUE(@Capture,'$.planId'),'')<>'019a-native-xrp-v1' OR
               TRY_CONVERT(uniqueidentifier,JSON_VALUE(@Capture,'$.runId')) IS NULL OR
               TRY_CONVERT(uniqueidentifier,JSON_VALUE(@Capture,'$.runId'))<>@RunId
                THROW 52105,'Demonstration inputs changed or evidence scope is invalid.',1;
            INSERT managed.DemoCapture(RunId,OwnerId,FundingA,FundingB,WalletA,WalletB,FundingInputs,FundingHash,Capture,CaptureHash,RecordedUtc)
            VALUES(@RunId,@ActorId,@FundingA,@FundingB,@walletA,@walletB,@evidence,@digest,@Capture,HASHBYTES('SHA2_256',@Capture),SYSUTCDATETIME());
        END;
        SELECT @evidence FundingInputs,@digest FundingHash,CONVERT(bit,CASE WHEN @Action='Seal' THEN 1 ELSE 0 END) AlreadySealed;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
GRANT EXECUTE ON managed.GuidedDemo TO AvklareManagedRuntime;
