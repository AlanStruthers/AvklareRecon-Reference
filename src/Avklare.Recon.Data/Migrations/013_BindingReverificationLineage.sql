CREATE TABLE binding.Lineage
(
    OperationId uniqueidentifier PRIMARY KEY REFERENCES binding.Assessment(OperationId),
    ParentOperationId uniqueidentifier NOT NULL REFERENCES binding.Assessment(OperationId),
    CONSTRAINT CK_BindingLineageDistinct CHECK (OperationId<>ParentOperationId)
);
GO
CREATE PROCEDURE binding.PublishReverification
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
        EXEC binding.Publish @OperationId,@VerificationId,@Proof,NULL,@Digest;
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
CREATE TRIGGER binding.LineageImmutable ON binding.Lineage AFTER UPDATE,DELETE AS
BEGIN
    IF EXISTS(SELECT 1 FROM deleted) THROW 51507,'Reverification lineage is immutable.',1;
END;
GO
GRANT EXECUTE ON binding.PublishReverification TO AvklareBindingRuntime;
DENY INSERT,UPDATE,DELETE ON binding.Lineage TO AvklareBindingRuntime,AvklareCaptureRuntime,
    AvklareVerificationRuntime,AvklareStatementRuntime;
