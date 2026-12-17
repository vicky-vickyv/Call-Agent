-- Issues a caller reported on the phone (run on the agent's own database). Kind "app": a problem with the application, mailed to the support team by a
-- background sender (queued, sending, sent, failed). Kind "project": a new issue created in the client's database (creating, created, failed);
-- IssueNumber is its number there. Safe to run again.
IF OBJECT_ID(N'dbo.IssueReport', N'U') IS NULL
CREATE TABLE dbo.IssueReport
(
    IssueId      uniqueidentifier NOT NULL CONSTRAINT PK_IssueReport PRIMARY KEY,
    CreatedUtc   datetime2(0)     NOT NULL CONSTRAINT DF_IssueReport_Created DEFAULT SYSUTCDATETIME(),
    CallSid      varchar(64)      NOT NULL,
    Realm        varchar(16)      NOT NULL,
    UserId       varchar(36)      NOT NULL,
    Kind         varchar(10)      NOT NULL,
    Level        varchar(10)      NULL,
    Project      nvarchar(200)    NULL,
    Description  nvarchar(2000)   NOT NULL,
    Status       varchar(10)      NOT NULL,
    IssueNumber  int              NULL,
    Attempts     int              NOT NULL CONSTRAINT DF_IssueReport_Attempts DEFAULT 0,
    NextTryUtc   datetime2(0)     NULL,
    SentUtc      datetime2(0)     NULL,
    ToEmail      nvarchar(512)    NULL,
    Error        nvarchar(500)    NULL
);
