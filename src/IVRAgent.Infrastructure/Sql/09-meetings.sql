-- Meetings: the demos, the meetings and the call-backs the agent takes, one row each, linked to the call they were made in. Run after 05-call-history.sql (the link is its
-- CallSid). Safe to run again. A flow writes a row with its "completion.save" (the demo and the call-back flows do), at the moment the caller says yes: the call is still running then,
-- so the link is the CallSid, and the call's history row (written when the call has ended) gets joined to it by the triggers below.
--
--   dbo.Meeting        one row per scheduled item: who, what, when (the caller's words; a concrete slot comes with the calendar), and the state of its calendar event
--   dbo.MeetingEvent   what happened to a meeting, in order: created, synced, sync_failed, rescheduled, cancelled (the first one is written by the trigger below)
--   dbo.MeetingByCall  a meeting with the call it came from, for a listing
--
-- Status:  requested (the caller's words are saved, nobody has set a time), scheduled (a calendar event exists), calendar_failed, cancelled, completed, no_show
-- Kind:    demo, meeting, bd_callback (the team could not take the call: someone calls back)
-- The calendar columns (CalendarId .. SyncError) stay empty until the calendar is connected: SyncStatus is 'none'.
-- To add a status or a kind later: drop and recreate its CHECK constraint.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.Meeting') IS NULL
CREATE TABLE dbo.Meeting
(
    MeetingId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Meeting PRIMARY KEY,
    MeetingRef       varchar(64)    NOT NULL CONSTRAINT UQ_Meeting_MeetingRef UNIQUE,   -- the public id (the flow's request id); later also the calendar event's id, so a retry cannot make a second event

    -- the call it was made in
    CallSid          varchar(64)    NOT NULL,                -- Twilio's id of the call (the same as dbo.CallHistory.CallSid; no foreign key: the call's row is written after the call ends)
    CallHistoryId    int            NULL,                    -- filled by the triggers when the call's history row exists

    -- what
    Kind             varchar(20)    NOT NULL,
    Source           varchar(30)    NOT NULL,                -- caller_asked | transfer_unanswered
    Title            nvarchar(200)  NOT NULL,
    Topic            nvarchar(500)  NULL,                    -- what they want to see, or why they want to be called
    Channel          varchar(20)    NOT NULL CONSTRAINT DF_Meeting_Channel DEFAULT ('video'),   -- video | phone | on_site

    -- who: as the caller said them (never corrected)
    CustomerName     nvarchar(200)  NOT NULL,
    CompanyName      nvarchar(200)  NULL,
    Phone            varchar(32)    NULL,
    Email            nvarchar(254)  NULL,
    ProjectsUserId        uniqueidentifier NULL,                  -- the user of the real database, when the number was on file (no foreign key: another database)
    ProjectsProjectId     int            NULL,

    -- when
    PreferredText    nvarchar(200)  NULL,                    -- exactly what the caller said ("Thursday afternoon")
    StartsAtUtc      datetime2(0)   NULL,                    -- the concrete slot: empty until one is agreed
    EndsAtUtc        datetime2(0)   NULL,
    DurationMinutes  int            NOT NULL CONSTRAINT DF_Meeting_Duration DEFAULT (30),
    TimeZone         varchar(64)    NULL,                    -- the IANA name the slot was spoken in (Asia/Kolkata)

    -- state
    Status           varchar(24)    NOT NULL CONSTRAINT DF_Meeting_Status DEFAULT ('requested'),
    CalendarId       varchar(200)   NULL,
    CalendarEventId  varchar(200)   NULL,
    CalendarEventUrl varchar(500)   NULL,
    SyncStatus       varchar(16)    NOT NULL CONSTRAINT DF_Meeting_SyncStatus DEFAULT ('none'),   -- none | pending | synced | failed
    SyncAttempts     int            NOT NULL CONSTRAINT DF_Meeting_SyncAttempts DEFAULT (0),
    SyncError        nvarchar(300)  NULL,                    -- the last error's text: never a key
    SyncedAt         datetime2(0)   NULL,

    CreatedAt        datetime2(0)   NOT NULL CONSTRAINT DF_Meeting_CreatedAt DEFAULT (SYSUTCDATETIME()),
    UpdatedAt        datetime2(0)   NOT NULL CONSTRAINT DF_Meeting_UpdatedAt DEFAULT (SYSUTCDATETIME()),

    CONSTRAINT CK_Meeting_Kind       CHECK (Kind IN ('demo', 'meeting', 'bd_callback')),
    CONSTRAINT CK_Meeting_Status     CHECK (Status IN ('requested', 'scheduled', 'calendar_failed', 'cancelled', 'completed', 'no_show')),
    CONSTRAINT CK_Meeting_SyncStatus CHECK (SyncStatus IN ('none', 'pending', 'synced', 'failed')),
    CONSTRAINT CK_Meeting_Slot       CHECK (EndsAtUtc IS NULL OR StartsAtUtc IS NULL OR EndsAtUtc > StartsAtUtc)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Meeting_CallSid' AND object_id = OBJECT_ID(N'dbo.Meeting'))
CREATE INDEX IX_Meeting_CallSid ON dbo.Meeting (CallSid);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Meeting_Status_Start' AND object_id = OBJECT_ID(N'dbo.Meeting'))
CREATE INDEX IX_Meeting_Status_Start ON dbo.Meeting (Status, StartsAtUtc) INCLUDE (Kind, CustomerName);
GO

IF OBJECT_ID(N'dbo.MeetingEvent') IS NULL
CREATE TABLE dbo.MeetingEvent
(
    MeetingEventId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_MeetingEvent PRIMARY KEY,
    MeetingId        int            NOT NULL CONSTRAINT FK_MeetingEvent_Meeting FOREIGN KEY REFERENCES dbo.Meeting (MeetingId) ON DELETE CASCADE,
    At               datetime2(0)   NOT NULL CONSTRAINT DF_MeetingEvent_At DEFAULT (SYSUTCDATETIME()),
    Event            varchar(20)    NOT NULL,                -- created | synced | sync_failed | rescheduled | cancelled
    Detail           nvarchar(300)  NULL
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MeetingEvent_Meeting' AND object_id = OBJECT_ID(N'dbo.MeetingEvent'))
CREATE INDEX IX_MeetingEvent_Meeting ON dbo.MeetingEvent (MeetingId, At);
GO

-- a new meeting: its first event, and the call's history row when that already exists (a meeting saved after the call's row)
CREATE OR ALTER TRIGGER dbo.TR_Meeting_AfterInsert ON dbo.Meeting AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    UPDATE m SET CallHistoryId = h.CallHistoryId
    FROM dbo.Meeting m
    JOIN inserted i ON i.MeetingId = m.MeetingId
    JOIN dbo.CallHistory h ON h.CallSid = m.CallSid
    WHERE m.CallHistoryId IS NULL;

    INSERT INTO dbo.MeetingEvent (MeetingId, Event, Detail)
    SELECT MeetingId, 'created', LEFT(Kind + ', ' + Status, 300) FROM inserted;
END;
GO

-- a call's history row, written when the call has ended: the meetings made in that call are linked to it
CREATE OR ALTER TRIGGER dbo.TR_CallHistory_LinkMeetings ON dbo.CallHistory AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    UPDATE m SET CallHistoryId = i.CallHistoryId
    FROM dbo.Meeting m
    JOIN inserted i ON i.CallSid = m.CallSid
    WHERE m.CallHistoryId IS NULL;
END;
GO

CREATE OR ALTER VIEW dbo.MeetingByCall AS
SELECT m.MeetingId, m.MeetingRef, m.Kind, m.Source, m.Status, m.SyncStatus, m.Title, m.CustomerName, m.CompanyName, m.Phone, m.Email,
       m.PreferredText, m.StartsAtUtc, m.EndsAtUtc, m.DurationMinutes, m.TimeZone, m.CalendarEventUrl, m.CreatedAt,
       m.CallSid, m.CallHistoryId,
       h.StartedAt AS CallStartedAt, h.Flow AS CallFlow, h.EndFlow AS CallEndFlow, h.TwilioStatus AS CallStatus, h.DurationSeconds AS CallSeconds,
       h.CallerKnown, h.Verified
FROM dbo.Meeting m
LEFT JOIN dbo.CallHistory h ON h.CallSid = m.CallSid;
GO
