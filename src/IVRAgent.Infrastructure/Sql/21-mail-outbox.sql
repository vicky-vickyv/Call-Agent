-- Reports the agent has been asked to email (run on the agent's own database). A background sender reads the "queued" rows, builds the report and sends it, so a call
-- never waits for the mail server. Status: queued, sending, sent, failed. ToEmail is filled when the mail is sent. Safe to run again.
IF OBJECT_ID(N'dbo.MailOutbox', N'U') IS NULL
CREATE TABLE dbo.MailOutbox
(
    MailId      uniqueidentifier NOT NULL CONSTRAINT PK_MailOutbox PRIMARY KEY,
    CreatedUtc  datetime2(0)     NOT NULL CONSTRAINT DF_MailOutbox_Created DEFAULT SYSUTCDATETIME(),
    CallSid     varchar(64)      NOT NULL,
    Realm       varchar(16)      NOT NULL,
    UserId      varchar(36)      NOT NULL,
    Report      varchar(40)      NOT NULL,
    Status      varchar(10)      NOT NULL CONSTRAINT DF_MailOutbox_Status DEFAULT 'queued',
    Attempts    int              NOT NULL CONSTRAINT DF_MailOutbox_Attempts DEFAULT 0,
    NextTryUtc  datetime2(0)     NULL,
    SentUtc     datetime2(0)     NULL,
    ToEmail     nvarchar(256)    NULL,
    Error       nvarchar(500)    NULL
);
