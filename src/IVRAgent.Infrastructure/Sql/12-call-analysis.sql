-- The after-call review of a call: one row per call. Run after 05-call-history.sql and 11-post-call-jobs.sql. Safe to run again.
--
--   Analytics     the whole review as JSON (the form of Data/post-call.json filled in, with the checks' notes); the flat columns below are copied from it so that screens can filter and count
--   Status        ok | needs_check (a check of the code found something to look at: see CheckNotes). The review is kept either way.
--   Scores        integers 0-100; the bands (green >= 80, orange 50-79, red < 50) are worked out when they are shown, from the PromptVersion's limits
--   Measured      talk share, silence, gaps and response times are computed in code from the recording, never asked of the model
--   Cost          what the review itself cost (tokens and dollars at the rates of Agent:CallHistory:Rates), so the cost of the review is always known
--   Summary and the quoted reasons hold words from the call: they are personal data like the transcript.
-- Agent:PostCall:Analysis:Table names this table; no table, no review.

IF OBJECT_ID(N'dbo.CallAnalysis') IS NULL
CREATE TABLE dbo.CallAnalysis
(
    CallAnalysisId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallAnalysis PRIMARY KEY,
    CallSid              varchar(64)    NOT NULL CONSTRAINT FK_CallAnalysis_CallHistory FOREIGN KEY REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE,
    Status               varchar(12)    NOT NULL,                -- ok | needs_check
    CheckNotes           nvarchar(400)  NULL,                    -- what the checks found (cited lines that do not exist, an outcome the facts do not support ...)
    PromptVersion        varchar(30)    NOT NULL,
    Model                varchar(60)    NULL,                    -- the model the answer named
    Flow                 varchar(100)   NULL,                    -- the flow the call ended in (its form was filled)

    Summary              nvarchar(1000) NULL,
    Intent               varchar(30)    NULL,
    Outcome              varchar(30)    NULL,
    Sentiment            varchar(10)    NULL,
    LeadPriority         varchar(10)    NULL,
    CallerScore          tinyint        NULL,
    AssistantScore       tinyint        NULL,
    OutcomeScore         tinyint        NULL,
    NeedsHuman           bit            NULL,
    NeedsHumanReason     nvarchar(300)  NULL,
    IssueCount           int            NOT NULL CONSTRAINT DF_CallAnalysis_IssueCount DEFAULT (0),      -- assistant_review entries
    ConflictCount        int            NOT NULL CONSTRAINT DF_CallAnalysis_ConflictCount DEFAULT (0),   -- fact_conflicts entries

    AssistantTalkPct     tinyint        NULL,                    -- measured: the assistant's share of the talk
    SilencePct           tinyint        NULL,                    -- measured: how much of the call nobody was talking
    LongestGapSeconds    decimal(6,1)   NULL,                    -- measured: the longest silent stretch
    MedianResponseSeconds decimal(5,1)  NULL,                    -- measured: from the caller stopping to the assistant starting, median

    InputTokens          int            NULL,
    CachedTokens         int            NULL,
    OutputTokens         int            NULL,
    CostUsd              decimal(10,5)  NULL,
    LatencyMs            int            NULL,
    ReviewedAt           datetime2(3)   NOT NULL CONSTRAINT DF_CallAnalysis_ReviewedAt DEFAULT (SYSUTCDATETIME()),

    Analytics            nvarchar(max)  NOT NULL,

    CONSTRAINT UQ_CallAnalysis_CallSid UNIQUE (CallSid),
    CONSTRAINT CK_CallAnalysis_Status  CHECK (Status IN ('ok', 'needs_check'))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallAnalysis_ReviewedAt' AND object_id = OBJECT_ID(N'dbo.CallAnalysis'))
CREATE INDEX IX_CallAnalysis_ReviewedAt ON dbo.CallAnalysis (ReviewedAt) INCLUDE (CostUsd);   -- the daily budget looks at today's cost
GO
