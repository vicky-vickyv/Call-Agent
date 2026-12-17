-- The second transcript of a call's recording: written after the call by a batch speech recogniser (Deepgram, one channel each), so that the review can compare it with
-- what the live recogniser heard. One row per call. Run after 05-call-history.sql. Safe to run again.
--
--   Utterances   a JSON array, in time order: [{"c":0,"s":1.2,"e":3.4,"t":"words","f":0.97}, ...]  c: 0 the caller (left channel), 1 the assistant (right channel); s and e: seconds
--                from the start of the recording; f: the recogniser's confidence. Words of the call: personal data, like the live transcript.
--   Why          why this call got one (it saved details, or a caller turn was recognised with low confidence, or every call)
--   CostUsd      the audio minutes of every channel (Deepgram bills multichannel audio per channel) at Agent:PostCall:SecondTranscript:PricePerMinuteUsd,
--                plus KeytermPricePerMinuteUsd when key terms were sent
-- Agent:PostCall:SecondTranscript:Table names this table; no table, no second transcript.

IF OBJECT_ID(N'dbo.CallSecondTranscript') IS NULL
CREATE TABLE dbo.CallSecondTranscript
(
    CallSecondTranscriptId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallSecondTranscript PRIMARY KEY,
    CallSid        varchar(64)    NOT NULL CONSTRAINT FK_CallSecondTranscript_CallHistory FOREIGN KEY REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE,
    Source         varchar(20)    NOT NULL,                 -- deepgram
    Model          varchar(40)    NULL,
    Why            nvarchar(200)  NULL,
    AudioSeconds   decimal(8,1)   NULL,
    Lines          int            NOT NULL CONSTRAINT DF_CallSecondTranscript_Lines DEFAULT (0),
    CostUsd        decimal(10,5)  NULL,
    LatencyMs      int            NULL,
    CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_CallSecondTranscript_CreatedAt DEFAULT (SYSUTCDATETIME()),
    Utterances     nvarchar(max)  NOT NULL,

    CONSTRAINT UQ_CallSecondTranscript_CallSid UNIQUE (CallSid)
);
GO
