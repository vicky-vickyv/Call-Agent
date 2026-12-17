-- A reference number for every reported issue, and the confirmation mail to the caller (run on the agent's own database, after 22). RefNo counts from
-- 1001 and is never reused. CallerStatus (queued, sending, sent, failed) is the caller's mail on its own; empty: none is owed. Safe to run again.
IF COL_LENGTH(N'dbo.IssueReport', N'RefNo') IS NULL
    ALTER TABLE dbo.IssueReport ADD RefNo int IDENTITY(1001,1) NOT NULL;
IF COL_LENGTH(N'dbo.IssueReport', N'CallerStatus') IS NULL
    ALTER TABLE dbo.IssueReport ADD
        CallerStatus     varchar(10)  NULL,
        CallerAttempts   int          NOT NULL CONSTRAINT DF_IssueReport_CallerAttempts DEFAULT 0,
        CallerNextTryUtc datetime2(0) NULL,
        CallerSentUtc    datetime2(0) NULL;
-- the alert mail when the support mail is given up (queued, sending, sent, failed; empty: none is owed)
IF COL_LENGTH(N'dbo.IssueReport', N'AlertStatus') IS NULL
    ALTER TABLE dbo.IssueReport ADD
        AlertStatus     varchar(10)  NULL,
        AlertAttempts   int          NOT NULL CONSTRAINT DF_IssueReport_AlertAttempts DEFAULT 0,
        AlertNextTryUtc datetime2(0) NULL;
