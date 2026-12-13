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
CREATE PROCEDURE managed.ClaimScoped
    @OperationId uniqueidentifier,@ActorId nvarchar(128),@SessionStamp nvarchar(512),
    @WalletId uniqueidentifier,@Epoch uniqueidentifier=NULL,@ObserveOnly bit=0 AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;
        IF @OperationId IS NULL OR @OperationId=CONVERT(uniqueidentifier,0x0)
            OR @WalletId IS NULL OR @WalletId=CONVERT(uniqueidentifier,0x0)
            OR @ActorId IS NULL OR DATALENGTH(@ActorId) NOT BETWEEN 2 AND 128
            OR @SessionStamp IS NULL OR DATALENGTH(@SessionStamp) NOT BETWEEN 2 AND 512
            OR @ObserveOnly IS NULL OR (@ObserveOnly=1 AND @Epoch IS NULL) OR @Epoch=CONVERT(uniqueidentifier,0x0)
            THROW 52002,'Invalid scoped managed claim.',1;

        -- Authorize acquires the same transaction-owned identity lock as the ordinary claim.
        EXEC portfolio.Authorize @ActorId,@SessionStamp,1;
        IF NOT EXISTS(SELECT 1 FROM managed.Operation q WHERE q.OperationId=@OperationId
            AND q.OwnerId COLLATE Latin1_General_100_BIN2=@ActorId COLLATE Latin1_General_100_BIN2
            AND q.WalletId=@WalletId AND
            ((@Epoch IS NULL AND q.Kind='Create' AND q.Epoch IS NULL) OR
             (@Epoch IS NOT NULL AND q.Kind='Fund' AND q.Epoch=@Epoch
                AND EXISTS(SELECT 1 FROM managed.LiveIntent l WHERE l.OperationId=q.OperationId))))
        BEGIN
            COMMIT;
            RETURN;
        END;

        DECLARE @now datetime2(7)=SYSUTCDATETIME(),@claimed int;
        IF @ObserveOnly=1
        BEGIN
            INSERT managed.Receipt
                SELECT OperationId,'Unknown',NULL,@now FROM managed.Operation
                WHERE OperationId=@OperationId AND State='Dispatch' AND LeaseUtc<=@now;
            UPDATE managed.Operation SET State='Awaiting'
                WHERE OperationId=@OperationId AND State='Dispatch' AND LeaseUtc<=@now;
            UPDATE managed.Operation SET State=CASE WHEN Passes<2 THEN 'Awaiting' ELSE 'Unresolved' END
                WHERE OperationId=@OperationId AND State='Observing' AND LeaseUtc<=@now;
            UPDATE managed.Operation SET State='Observing',Fence=Fence+1,LeaseUtc=DATEADD(second,130,@now),Passes=Passes+1
                WHERE OperationId=@OperationId AND State='Awaiting' AND Passes<2;
            SET @claimed=@@ROWCOUNT;
        END
        ELSE
        BEGIN
            UPDATE managed.Operation SET State='Refused' WHERE OperationId=@OperationId
                AND State IN('Queued','Leased') AND
                (CreatedUtc<DATEADD(minute,-10,@now) OR (State='Leased' AND LeaseUtc<=@now AND Claims>=3));
            UPDATE managed.Operation SET State='Leased',Fence=Fence+1,LeaseUtc=DATEADD(second,130,@now),Claims=Claims+1
                WHERE OperationId=@OperationId AND (State='Queued' OR (State='Leased' AND LeaseUtc<=@now));
            SET @claimed=@@ROWCOUNT;
        END;
        IF @claimed=1
            SELECT OperationId,WalletId,OwnerId,CASE WHEN @ObserveOnly=1 THEN 'Observe' ELSE Kind END Kind,
                Fence,Address,Generation,AnchorIndex,AnchorHash,CONVERT(varchar(20),AmountDrops) AmountDrops,
                (SELECT TransactionHash FROM managed.Receipt WHERE OperationId=q.OperationId) AcknowledgedHash
            FROM managed.Operation q WHERE OperationId=@OperationId;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
GRANT EXECUTE ON managed.ClaimScoped TO AvklareManagedRuntime;
