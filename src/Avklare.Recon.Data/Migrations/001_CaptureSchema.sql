CREATE SCHEMA capture;
GO
CREATE FUNCTION capture.IsQuantity(@value nvarchar(max))
RETURNS bit WITH SCHEMABINDING
AS
BEGIN
    IF @value IS NULL OR DATALENGTH(@value) NOT BETWEEN 2 AND 772 RETURN 0;
    DECLARE @negative bit = 0, @point int = 0, @index int = 1, @length int, @digit int;
    IF UNICODE(LEFT(@value, 1)) = 45
    BEGIN
        SET @negative = 1;
        SET @value = SUBSTRING(@value, 2, 386);
    END;

    SET @length = DATALENGTH(@value) / 2;
    WHILE @index <= @length
    BEGIN
        SET @digit = UNICODE(SUBSTRING(@value COLLATE Latin1_General_100_BIN2, @index, 1));
        IF @digit = 46 AND @point = 0 SET @point = @index;
        ELSE IF @digit IS NULL OR @digit NOT BETWEEN 48 AND 57 RETURN 0;
        SET @index += 1;
    END;

    DECLARE @whole int = CASE WHEN @point = 0 THEN @length ELSE @point - 1 END;
    IF @whole NOT BETWEEN 1 AND 256 OR (@whole > 1 AND UNICODE(LEFT(@value, 1)) = 48) RETURN 0;
    IF @point > 0 AND (@length - @point NOT BETWEEN 1 AND 128 OR UNICODE(RIGHT(@value, 1)) = 48) RETURN 0;
    IF @negative = 1 AND @length = 1 AND UNICODE(@value) = 48 RETURN 0;
    RETURN 1;
END;
GO
CREATE TABLE capture.Network
(
    NetworkId int IDENTITY PRIMARY KEY,
    SourceKey varbinary(257) NOT NULL,
    NetworkKey varbinary(257) NOT NULL,
    UNIQUE (SourceKey, NetworkKey)
);
CREATE TABLE capture.Run
(
    RunId uniqueidentifier PRIMARY KEY,
    NetworkId int NOT NULL REFERENCES capture.Network(NetworkId),
    AccountKey varbinary(257) NOT NULL,
    CurrencyKey varbinary(257) NOT NULL,
    IssuerKey varbinary(257) NOT NULL,
    FirstSequence bigint NOT NULL,
    LastSequence bigint NOT NULL,
    IndependentReference varbinary(257) NULL,
    State tinyint NOT NULL DEFAULT 0 CHECK (State IN (0,1,2)),
    Diagnostic nvarchar(max) NULL,
    CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (RunId, NetworkId),
    CHECK (FirstSequence > 0 AND LastSequence >= FirstSequence)
);
CREATE TABLE capture.Expected
(
    RunId uniqueidentifier NOT NULL REFERENCES capture.Run(RunId),
    RecordKey varbinary(257) NOT NULL,
    PRIMARY KEY (RunId, RecordKey)
);
CREATE TABLE capture.Page
(
    RunId uniqueidentifier NOT NULL REFERENCES capture.Run(RunId),
    PageNumber int NOT NULL CHECK (PageNumber > 0),
    RawPayload varbinary(max) NOT NULL CHECK (DATALENGTH(RawPayload) > 0),
    RequestMarker varbinary(max) NULL,
    NextMarker varbinary(max) NULL,
    FirstSequence bigint NOT NULL,
    LastSequence bigint NOT NULL,
    PRIMARY KEY (RunId, PageNumber),
    CHECK (FirstSequence > 0 AND LastSequence >= FirstSequence)
);
CREATE TABLE capture.PageRecord
(
    RunId uniqueidentifier NOT NULL,
    PageNumber int NOT NULL,
    RecordKey varbinary(257) NOT NULL,
    PRIMARY KEY (RunId, PageNumber, RecordKey),
    FOREIGN KEY (RunId, PageNumber) REFERENCES capture.Page(RunId, PageNumber)
);
CREATE TABLE capture.Gap
(
    RunId uniqueidentifier NOT NULL,
    PageNumber int NOT NULL,
    FirstSequence bigint NOT NULL,
    LastSequence bigint NOT NULL,
    PRIMARY KEY (RunId, PageNumber, FirstSequence, LastSequence),
    FOREIGN KEY (RunId, PageNumber) REFERENCES capture.Page(RunId, PageNumber),
    CHECK (FirstSequence > 0 AND LastSequence >= FirstSequence)
);
CREATE TABLE capture.Record
(
    RecordId bigint IDENTITY PRIMARY KEY,
    NetworkId int NOT NULL REFERENCES capture.Network(NetworkId),
    RecordKey varbinary(257) NOT NULL,
    Sequence bigint NOT NULL CHECK (Sequence > 0),
    RawPayload varbinary(max) NOT NULL CHECK (DATALENGTH(RawPayload) > 0),
    UNIQUE (NetworkId, RecordKey),
    UNIQUE (RecordId, NetworkId)
);
CREATE TABLE capture.Movement
(
    RecordId bigint NOT NULL REFERENCES capture.Record(RecordId),
    AccountKey varbinary(257) NOT NULL,
    CurrencyKey varbinary(257) NOT NULL,
    IssuerKey varbinary(257) NOT NULL,
    ComponentKey varbinary(257) NOT NULL,
    Quantity varchar(386) COLLATE Latin1_General_100_BIN2 NOT NULL CHECK (capture.IsQuantity(Quantity) = 1),
    PRIMARY KEY NONCLUSTERED (RecordId, AccountKey, CurrencyKey, IssuerKey, ComponentKey)
);
CREATE CLUSTERED INDEX Movement_ByRecord ON capture.Movement(RecordId);
CREATE TABLE capture.Member
(
    RunId uniqueidentifier NOT NULL,
    RecordId bigint NOT NULL,
    NetworkId int NOT NULL,
    PRIMARY KEY (RunId, RecordId),
    FOREIGN KEY (RunId, NetworkId) REFERENCES capture.Run(RunId, NetworkId),
    FOREIGN KEY (RecordId, NetworkId) REFERENCES capture.Record(RecordId, NetworkId)
);
CREATE TABLE capture.CaptureCheckpoint
(
    NetworkId int NOT NULL REFERENCES capture.Network(NetworkId),
    AccountKey varbinary(257) NOT NULL,
    CurrencyKey varbinary(257) NOT NULL,
    IssuerKey varbinary(257) NOT NULL,
    FirstSequence bigint NOT NULL,
    LastSequence bigint NOT NULL,
    RunId uniqueidentifier NOT NULL,
    FOREIGN KEY (RunId, NetworkId) REFERENCES capture.Run(RunId, NetworkId),
    PRIMARY KEY (NetworkId, AccountKey, CurrencyKey, IssuerKey, FirstSequence),
    CHECK (FirstSequence > 0 AND LastSequence >= FirstSequence)
);
CREATE TABLE capture.BalanceObservation
(
    ObservationId uniqueidentifier PRIMARY KEY,
    RunId uniqueidentifier NOT NULL REFERENCES capture.Run(RunId),
    Sequence bigint NOT NULL CHECK (Sequence >= 0),
    EvidenceKey varbinary(257) NOT NULL,
    Quantity varchar(386) COLLATE Latin1_General_100_BIN2 NOT NULL CHECK (capture.IsQuantity(Quantity) = 1),
    UNIQUE (ObservationId, RunId)
);
CREATE TABLE capture.Reconciliation
(
    ReconciliationId uniqueidentifier PRIMARY KEY,
    RunId uniqueidentifier NOT NULL REFERENCES capture.Run(RunId),
    CoverageStatus tinyint NOT NULL CHECK (CoverageStatus IN (0,1,2)),
    CoverageReasons int NOT NULL,
    BalanceStatus tinyint NOT NULL CHECK (BalanceStatus IN (0,1,2)),
    BalanceReasons int NOT NULL,
    OpeningEvidencePayload varbinary(max) NULL,
    ClosingEvidencePayload varbinary(max) NULL,
    OpeningId uniqueidentifier NULL,
    ClosingId uniqueidentifier NULL,
    MovementTotal varchar(386) NOT NULL CHECK (capture.IsQuantity(MovementTotal) = 1),
    CalculatedClosing varchar(386) NULL CHECK (CalculatedClosing IS NULL OR capture.IsQuantity(CalculatedClosing) = 1),
    Difference varchar(386) NULL CHECK (Difference IS NULL OR capture.IsQuantity(Difference) = 1),
    CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    FOREIGN KEY (OpeningId, RunId) REFERENCES capture.BalanceObservation(ObservationId, RunId),
    FOREIGN KEY (ClosingId, RunId) REFERENCES capture.BalanceObservation(ObservationId, RunId)
);
GO
CREATE TYPE capture.RecordKeys AS TABLE (RecordKey varbinary(257) NOT NULL PRIMARY KEY);
GO
CREATE TYPE capture.Intervals AS TABLE
(
    FirstSequence bigint NOT NULL,
    LastSequence bigint NOT NULL,
    PRIMARY KEY (FirstSequence, LastSequence)
);
GO
CREATE TYPE capture.Movements AS TABLE
(
    AccountKey varbinary(257) NOT NULL,
    CurrencyKey varbinary(257) NOT NULL,
    IssuerKey varbinary(257) NOT NULL,
    ComponentKey varbinary(257) NOT NULL,
    Quantity nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
);
