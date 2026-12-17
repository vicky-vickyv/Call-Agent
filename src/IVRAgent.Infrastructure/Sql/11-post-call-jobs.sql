-- Post-call jobs: the work that is done for a call AFTER it has ended, one row per call and stage, kept in the database so that none of it is lost when the application
-- restarts or a service is down. Run after 05-call-history.sql (a job belongs to the call's row there). Safe to run again.
--
--   The application creates the first job ("inputs", which only checks that what later stages need is there) in the SAME transaction as the call's row in dbo.CallHistory,
--   so a call has both or neither. A worker in the application claims due jobs, runs their stage and writes the outcome here. Nothing in this table is said on a call, and no
--   word the caller said is kept in it: Result is a short JSON of counts, names and checks.
--   Agent:PostCall in the settings names this table (Table), so the table is data, never a name in the code; no table, no jobs.
--
-- Status:  pending (waiting for its turn, a retry, or an input that has not arrived: see WaitingFor), running (a worker holds the lease), done, failed (gave up after MaxAttempts),
--          skipped (the stage said it does not apply)
-- Lease:   a worker that claims a job gets a new LeaseToken and a LockedUntil. Every change it makes afterwards must carry that token: once another worker has claimed the job
--          (because the lease ran out) the first one's changes are refused. Revision goes up with every change, so two workers cannot claim the same job.
-- Waiting: a stage that is waiting for an input (the recording file, Twilio's final status) leaves the job pending with WaitingFor, WaitUntil (the last moment to wait) and
--          NextAttemptAt (when to look again). That is not a failure and does not use up an attempt.
-- Environment: local | development | production. A worker only touches the jobs of its own environment, so a development server and a PC that share a database leave each other's calls alone.

IF OBJECT_ID(N'dbo.PostCallJob') IS NULL
CREATE TABLE dbo.PostCallJob
(
    PostCallJobId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PostCallJob PRIMARY KEY,
    CallSid        varchar(64)    NOT NULL CONSTRAINT FK_PostCallJob_CallHistory FOREIGN KEY REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE,
    Stage          varchar(30)    NOT NULL,                -- inputs (more stages are added by their own scripts)
    Environment    varchar(16)    NOT NULL,                -- local | development | production
    Status         varchar(10)    NOT NULL CONSTRAINT DF_PostCallJob_Status DEFAULT ('pending'),
    Attempts       int            NOT NULL CONSTRAINT DF_PostCallJob_Attempts DEFAULT (0),   -- runs that failed, or whose lease ran out; waiting for an input is not an attempt
    Revision       int            NOT NULL CONSTRAINT DF_PostCallJob_Revision DEFAULT (0),   -- +1 with every change: the claim of a job is conditional on it
    NextAttemptAt  datetime2(3)   NOT NULL,                -- UTC: not before this time
    LockedBy       varchar(100)   NULL,                    -- the worker instance that holds it
    LockedUntil    datetime2(3)   NULL,                    -- UTC: the end of the lease (renewed while the stage runs)
    LeaseToken     varchar(36)    NULL,                    -- the holder's proof; a new one for every claim
    WaitingFor     varchar(200)   NULL,                    -- the input a pending job is waiting for ("recording", "twilio status")
    WaitUntil      datetime2(3)   NULL,                    -- UTC: the last moment to wait for it; the stage then finishes with what it has
    LastError      nvarchar(400)  NULL,
    Result         nvarchar(2000) NULL,                    -- the stage's outcome, a short JSON
    CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_PostCallJob_CreatedAt DEFAULT (SYSUTCDATETIME()),
    UpdatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_PostCallJob_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    CompletedAt    datetime2(3)   NULL,

    CONSTRAINT UQ_PostCallJob_Call_Stage    UNIQUE (CallSid, Stage),   -- one job per call and stage: a repeated callback or sweep cannot make a second
    CONSTRAINT CK_PostCallJob_Environment   CHECK (Environment IN ('local', 'development', 'production')),
    CONSTRAINT CK_PostCallJob_Status        CHECK (Status IN ('pending', 'running', 'done', 'failed', 'skipped')),
    CONSTRAINT CK_PostCallJob_Lease         CHECK (Status <> 'running' OR (LeaseToken IS NOT NULL AND LockedBy IS NOT NULL AND LockedUntil IS NOT NULL))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PostCallJob_Due' AND object_id = OBJECT_ID(N'dbo.PostCallJob'))
CREATE INDEX IX_PostCallJob_Due ON dbo.PostCallJob (Environment, Status, NextAttemptAt) INCLUDE (Stage, LockedUntil);
GO
