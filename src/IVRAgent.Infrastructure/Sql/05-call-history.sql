-- One row per finished call: what a listing page or a dashboard needs, without opening the call's file. Run after 03-knowledge-and-saved-requests.sql
-- (it needs nothing from the other tables). Safe to run again.
--
--   The application writes the row itself when a call has ended (Agent:CallHistory in appsettings.json: Enabled, Connection, Table,
--   WaitForTwilioMs): it waits a few seconds for Twilio's final status of the call, then saves what it knows.
--   Nothing the caller SAID is here: the numbers are masked, typed keys are never kept, and the words stay in the call's own file
--   (call-records/<CallSid>.json, see CallRecordFile) and the recording (RecordingFile) in the application's folders.

IF OBJECT_ID(N'dbo.CallHistory') IS NULL
CREATE TABLE dbo.CallHistory
(
    CallHistoryId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallHistory PRIMARY KEY,
    CallSid              varchar(64)    NOT NULL CONSTRAINT UQ_CallHistory_CallSid UNIQUE,   -- Twilio's id of the call: also the name of its record and recording
    Tag                  varchar(32)    NULL,                -- the short form the log uses: twilio:xxxxxx

    -- when and how long
    StartedAt            datetimeoffset(0) NOT NULL,         -- when the application first heard of the call
    EndedAt              datetimeoffset(0) NULL,
    DurationSeconds      decimal(8,1)   NULL,                -- as the application measured it (the audio stream)
    TwilioStatus         varchar(30)    NULL,                -- completed, busy, no-answer, failed, canceled (Twilio's last word)
    TwilioDurationSeconds int           NULL,
    TwilioError          varchar(30)    NULL,

    -- who and through what
    Direction            varchar(20)    NULL,                -- inbound
    Source               varchar(40)    NOT NULL,            -- phone | dev phone, through our number | dev phone, straight to the agent
    CallerNumber         varchar(40)    NULL,                -- MASKED, like in the log (+15*****7011)
    CalledNumber         varchar(40)    NULL,
    CallAs               nvarchar(150)  NULL,                -- the dev phone's "call as" choice; empty for a real phone
    CallerKnown          bit            NOT NULL CONSTRAINT DF_CallHistory_CallerKnown DEFAULT (0),   -- the number is on file (known, NOT verified)
    Verified             bit            NOT NULL CONSTRAINT DF_CallHistory_Verified DEFAULT (0),      -- the caller passed the passcode check
    WrongTries           int            NOT NULL CONSTRAINT DF_CallHistory_WrongTries DEFAULT (0),    -- wrong verification attempts (a count, never the digits)

    -- which agent
    Flow                 varchar(100)   NULL,                -- the flow that answered
    EndFlow              varchar(100)   NULL,                -- the flow the call ended in (after the menu key or a hand-off)
    Persona              nvarchar(100)  NULL,
    Organization         nvarchar(150)  NULL,

    -- how it ended
    EndReason            nvarchar(400)  NULL,                -- in words
    EndedBy              varchar(30)    NULL,                -- caller | agent | silence | time limit | credit | failed replies | could not start | speech recognition | audio stream | declined | app stopped | other
    ReachedUpTo          varchar(4)     NULL,                -- the last checkpoint of the call's path it reached (C6 to C16)
    CheckpointsPassed    int            NOT NULL CONSTRAINT DF_CallHistory_CheckpointsPassed DEFAULT (0),   -- of 15
    FailedCheckpoint     nvarchar(400)  NULL,                -- the first one that broke, with its reason
    Problems             int            NOT NULL CONSTRAINT DF_CallHistory_Problems DEFAULT (0),

    -- what happened in it
    Turns                int            NOT NULL CONSTRAINT DF_CallHistory_Turns DEFAULT (0),           -- things the caller said or typed
    IgnoredTurns         int            NOT NULL CONSTRAINT DF_CallHistory_IgnoredTurns DEFAULT (0),    -- ... while the agent was speaking
    Replies              int            NOT NULL CONSTRAINT DF_CallHistory_Replies DEFAULT (0),
    Failures             int            NOT NULL CONSTRAINT DF_CallHistory_Failures DEFAULT (0),        -- replies that failed
    KeysPressed          int            NOT NULL CONSTRAINT DF_CallHistory_KeysPressed DEFAULT (0),
    MenuChoice           nvarchar(60)   NULL,                -- the first menu key's meaning ("project details")
    Lookups              int            NOT NULL CONSTRAINT DF_CallHistory_Lookups DEFAULT (0),
    HandOffs             int            NOT NULL CONSTRAINT DF_CallHistory_HandOffs DEFAULT (0),
    GuardReplaced        int            NOT NULL CONSTRAINT DF_CallHistory_GuardReplaced DEFAULT (0),   -- sentences the claim guard replaced
    RequestSaved         bit            NOT NULL CONSTRAINT DF_CallHistory_RequestSaved DEFAULT (0),
    RequestId            varchar(64)    NULL,

    -- speed
    GreetingStartMs      int            NULL,                -- from the stream start to the first greeting audio
    AvgFirstAudioMs      int            NULL,                -- per reply: from the end of the caller's turn to the first audio sent
    MaxFirstAudioMs      int            NULL,
    ReplySpeechSeconds   decimal(8,1)   NULL,                -- seconds of speech of the model's replies

    -- audio
    FramesIn             bigint         NOT NULL CONSTRAINT DF_CallHistory_FramesIn DEFAULT (0),
    FramesOut            bigint         NOT NULL CONSTRAINT DF_CallHistory_FramesOut DEFAULT (0),
    BytesIn              bigint         NOT NULL CONSTRAINT DF_CallHistory_BytesIn DEFAULT (0),
    BytesOut             bigint         NOT NULL CONSTRAINT DF_CallHistory_BytesOut DEFAULT (0),
    RecordingFile        varchar(80)    NULL,
    RecordingSeconds     decimal(8,1)   NULL,
    RecordingBytes       bigint         NULL,
    CallRecordFile       varchar(80)    NULL,                -- the call's own file: checkpoints, transcript, timings

    SavedAt              datetimeoffset(0) NOT NULL CONSTRAINT DF_CallHistory_SavedAt DEFAULT (SYSDATETIMEOFFSET())
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallHistory_StartedAt' AND object_id = OBJECT_ID(N'dbo.CallHistory'))
CREATE INDEX IX_CallHistory_StartedAt ON dbo.CallHistory (StartedAt DESC);
GO
