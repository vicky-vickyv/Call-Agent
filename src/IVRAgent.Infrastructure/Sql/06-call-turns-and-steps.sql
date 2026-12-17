-- The time and the cost of each reply and each step of a call: what is needed to see WHERE the time goes between the caller's last word and the agent's first. Run after
-- 05-call-history.sql. Safe to run again. The application writes these rows with the call's row in dbo.CallHistory (Agent:CallHistory: TurnTable and StepTable;
-- no table, no rows). Counts, times and tokens only: nothing the caller or the agent said.
--
--   dbo.CallHistory  gets the totals of the call: model requests and tokens, time in the model and in lookups, characters spoken, seconds listened, an estimated cost
--                    (only when every rate is set in Agent:CallHistory:Rates: the usage columns are the facts, the cost is an estimate)
--   dbo.CallTurn     one row per REPLY of the agent: what started it, how it ended, and the time to each part, from the end of the caller's turn
--   dbo.CallStep     one row per STEP of a reply, in order, with its start and length in milliseconds from the start of the call, and GapMs: the time since the step before it ended

IF COL_LENGTH(N'dbo.CallHistory', N'LlmRequests') IS NULL
ALTER TABLE dbo.CallHistory ADD
    LlmRequests          int            NOT NULL CONSTRAINT DF_CallHistory_LlmRequests DEFAULT (0),          -- requests to the model, also those of replies that were stopped
    LlmPromptTokens      int            NOT NULL CONSTRAINT DF_CallHistory_LlmPromptTokens DEFAULT (0),
    LlmCachedTokens      int            NOT NULL CONSTRAINT DF_CallHistory_LlmCachedTokens DEFAULT (0),      -- of the prompt tokens, those read from the model's cache
    LlmCompletionTokens  int            NOT NULL CONSTRAINT DF_CallHistory_LlmCompletionTokens DEFAULT (0),
    LlmMs                bigint         NOT NULL CONSTRAINT DF_CallHistory_LlmMs DEFAULT (0),                -- time in the model, all requests added
    LookupMs             bigint         NOT NULL CONSTRAINT DF_CallHistory_LookupMs DEFAULT (0),             -- time in lookups (the database and the code around it)
    TtsChars             int            NOT NULL CONSTRAINT DF_CallHistory_TtsChars DEFAULT (0),             -- characters the voice spoke
    ListenSeconds        decimal(8,1)   NULL,                                                                -- seconds of the caller's audio heard
    EstimatedCostUsd     decimal(10,5)  NULL;                                                                -- from the usage and the rates in the settings; NULL without rates
GO

IF OBJECT_ID(N'dbo.CallTurn') IS NULL
CREATE TABLE dbo.CallTurn
(
    CallTurnId           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallTurn PRIMARY KEY,
    CallSid              varchar(64)    NOT NULL CONSTRAINT FK_CallTurn_CallHistory FOREIGN KEY REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE,
    Turn                 int            NOT NULL,            -- the reply's number in the call (1 is the greeting)
    StartedBy            varchar(20)    NOT NULL,            -- greeting | speech | keys | menu | menu key | failure | timer
    Kind                 varchar(20)    NOT NULL,            -- Greeting | Llm | Menu | Fallback | Goodbye
    Outcome              varchar(20)    NOT NULL,            -- spoken | failed | cancelled | interrupted
    StartedAtMs          bigint         NOT NULL,            -- when the caller's turn ended, from the start of the stream
    SttConfidence        decimal(4,2)   NULL,                -- speech recognition's confidence in the words (speech turns)
    CallerChars          int            NOT NULL CONSTRAINT DF_CallTurn_CallerChars DEFAULT (0),   -- how much the caller said or typed: a length, never the words
    Interrupted          bit            NOT NULL CONSTRAINT DF_CallTurn_Interrupted DEFAULT (0),
    Rounds               int            NOT NULL CONSTRAINT DF_CallTurn_Rounds DEFAULT (0),
    LlmRequests          int            NOT NULL CONSTRAINT DF_CallTurn_LlmRequests DEFAULT (0),
    LlmFirstTextMs       int            NULL,                -- the first request: from sending it to its first words
    LlmMs                int            NOT NULL CONSTRAINT DF_CallTurn_LlmMs DEFAULT (0),         -- all its requests added
    PromptTokens         int            NOT NULL CONSTRAINT DF_CallTurn_PromptTokens DEFAULT (0),
    CachedTokens         int            NOT NULL CONSTRAINT DF_CallTurn_CachedTokens DEFAULT (0),
    CompletionTokens     int            NOT NULL CONSTRAINT DF_CallTurn_CompletionTokens DEFAULT (0),
    ToolCalls            int            NOT NULL CONSTRAINT DF_CallTurn_ToolCalls DEFAULT (0),
    Lookups              int            NOT NULL CONSTRAINT DF_CallTurn_Lookups DEFAULT (0),
    LookupMs             int            NOT NULL CONSTRAINT DF_CallTurn_LookupMs DEFAULT (0),
    Guarded              int            NOT NULL CONSTRAINT DF_CallTurn_Guarded DEFAULT (0),
    FirstTextMs          int            NULL,                -- from the end of the caller's turn to the first words
    FirstSentenceMs      int            NULL,
    FirstAudioMs         int            NULL,                -- ... to the first audio sent to Twilio: the wait the caller feels
    PlayedMs             int            NULL,                -- ... until Twilio said the caller had heard it all
    SpokenChars          int            NOT NULL CONSTRAINT DF_CallTurn_SpokenChars DEFAULT (0),
    SpeechSeconds        decimal(8,1)   NOT NULL CONSTRAINT DF_CallTurn_SpeechSeconds DEFAULT (0),
    Failure              nvarchar(300)  NULL,
    CONSTRAINT UQ_CallTurn_Call_Turn UNIQUE (CallSid, Turn)
);
GO

IF OBJECT_ID(N'dbo.CallStep') IS NULL
CREATE TABLE dbo.CallStep
(
    CallStepId           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallStep PRIMARY KEY,
    CallSid              varchar(64)    NOT NULL CONSTRAINT FK_CallStep_CallHistory FOREIGN KEY REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE,
    Turn                 int            NOT NULL,
    Seq                  int            NOT NULL,            -- the order within the reply
    Step                 varchar(30)    NOT NULL,            -- end_of_turn | llm_request | lookup | first_text | first_sentence | first_audio | played | ignored
    StartMs              bigint         NOT NULL,            -- from the start of the stream
    DurationMs           int            NOT NULL CONSTRAINT DF_CallStep_DurationMs DEFAULT (0),    -- 0 for a moment (first_audio ...)
    GapMs                int            NULL,                -- since the step before it ended (NULL for the first of a reply)
    Detail               nvarchar(200)  NULL,                -- what triggered it, or which round, or which lookup and its result
    FirstTextMs          int            NULL,                -- llm_request: from sending to the first words
    PromptTokens         int            NULL,
    CachedTokens         int            NULL,
    CompletionTokens     int            NULL,
    RowsFound            int            NULL,                -- lookup: rows it returned
    CONSTRAINT UQ_CallStep_Call_Turn_Seq UNIQUE (CallSid, Turn, Seq)
);
GO
