-- The things a review found, one row each, so that screens can count and list them; and a view that puts a call, its review and its counts side by side.
-- Run after 12-call-analysis.sql. Safe to run again.
--
--   Kind      what sort of finding it is, as the instructions file (Data/post-call.json, "issues") names it: assistant_issue, fact_conflict, recognition_flag, objection, risk,
--             sensitive_data, commitment, unanswered_question ... (no check constraint: a new kind is a change to the file, not to the table)
--   Line      the N line of the review's transcript the entry is about (the entries about a line that does not exist are dropped before they are saved)
--   Type      the kind of issue (wrong_info, repeated_question ...) or who is probably right (said | saved | unclear, live | second | unclear)
--   Text      the reviewer's words about it: personal data, like the transcript

IF OBJECT_ID(N'dbo.CallAnalysisIssue') IS NULL
CREATE TABLE dbo.CallAnalysisIssue
(
    CallAnalysisIssueId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallAnalysisIssue PRIMARY KEY,
    CallSid        varchar(64)    NOT NULL CONSTRAINT FK_CallAnalysisIssue_CallAnalysis FOREIGN KEY REFERENCES dbo.CallAnalysis (CallSid) ON DELETE CASCADE,
    Kind           varchar(20)    NOT NULL,
    Line           int            NULL,
    Type           varchar(30)    NULL,
    Severity       varchar(10)    NULL,
    Text           nvarchar(1000) NULL,
    CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_CallAnalysisIssue_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO

IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CallAnalysisIssue_Kind' AND parent_object_id = OBJECT_ID(N'dbo.CallAnalysisIssue'))
ALTER TABLE dbo.CallAnalysisIssue DROP CONSTRAINT CK_CallAnalysisIssue_Kind;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallAnalysisIssue_CallSid' AND object_id = OBJECT_ID(N'dbo.CallAnalysisIssue'))
CREATE INDEX IX_CallAnalysisIssue_CallSid ON dbo.CallAnalysisIssue (CallSid, Kind);
GO

-- One row per reviewed call: the call's history row, its review, how many things of each kind were found and the exact counts of the conversation. DurationSeconds is the time with
-- the assistant; TransferSeconds is how long a person talked to the caller after a hand-off (Twilio's figure: that part is not recorded); TotalSeconds is the two together.
-- Resolution, ClosureLikelihood and CallerEffort are the reviewer's opinions (read out of the review's JSON); the conversation counts come from the call's own record, not from the
-- reviewer. A review made before a field existed has NULL there. The bands follow the limits of the instructions file in use when the review was made.
CREATE OR ALTER VIEW dbo.CallAnalysisByCall
AS
SELECT  h.CallSid, h.StartedAt, h.CallerNumber, h.Flow AS StartFlow, h.EndFlow, h.EndedBy, h.DurationSeconds, h.RequestSaved, h.TransferOutcome, h.TransferSeconds,
        h.DurationSeconds + COALESCE(h.TransferSeconds, 0) AS TotalSeconds,
        a.Status, a.CheckNotes, a.PromptVersion, a.Intent, a.Outcome, a.Sentiment, a.LeadPriority, a.NeedsHuman, a.NeedsHumanReason, a.Summary,
        JSON_VALUE(a.Analytics, '$.review.resolution.state') AS Resolution,
        JSON_VALUE(a.Analytics, '$.review.closure.likelihood') AS ClosureLikelihood,
        JSON_VALUE(a.Analytics, '$.review.caller_effort.level') AS CallerEffort,
        a.CallerScore, a.AssistantScore, a.OutcomeScore,
        CASE WHEN a.AssistantScore >= 80 THEN 'green' WHEN a.AssistantScore >= 50 THEN 'orange' WHEN a.AssistantScore IS NOT NULL THEN 'red' END AS AssistantBand,
        a.AssistantTalkPct, a.SilencePct, a.LongestGapSeconds, a.MedianResponseSeconds,
        COALESCE(i.AssistantIssues, 0) AS AssistantIssues, COALESCE(i.FactConflicts, 0) AS FactConflicts, COALESCE(i.RecognitionFlags, 0) AS RecognitionFlags,
        COALESCE(i.Objections, 0) AS Objections, COALESCE(i.Risks, 0) AS Risks, COALESCE(i.SensitiveData, 0) AS SensitiveData, COALESCE(i.Commitments, 0) AS Commitments,
        COALESCE(i.UnansweredQuestions, 0) AS UnansweredQuestions,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.callerTurns') AS int) AS CallerTurns,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.assistantReplies') AS int) AS AssistantReplies,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.callerWords') AS int) AS CallerWords,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.assistantWords') AS int) AS AssistantWords,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.keysPressed') AS int) AS KeysPressed,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.lookups') AS int) AS Lookups,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.handOffs') AS int) AS HandOffs,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.guardReplaced') AS int) AS GuardReplaced,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.cutOffReplies') AS int) AS CutOffReplies,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.interruptions') AS int) AS Interruptions,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.lowConfidenceTurns') AS int) AS LowConfidenceTurns,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.averageFirstAudioMs') AS int) AS AverageFirstAudioMs,
        TRY_CAST(JSON_VALUE(a.Analytics, '$.conversation.slowestFirstAudioMs') AS int) AS SlowestFirstAudioMs,
        a.CostUsd AS ReviewCostUsd, s.CostUsd AS SecondTranscriptCostUsd, a.ReviewedAt
FROM    dbo.CallAnalysis a
JOIN    dbo.CallHistory h ON h.CallSid = a.CallSid
LEFT JOIN dbo.CallSecondTranscript s ON s.CallSid = a.CallSid
LEFT JOIN (SELECT CallSid,
                  SUM(CASE WHEN Kind = 'assistant_issue'      THEN 1 ELSE 0 END) AS AssistantIssues,
                  SUM(CASE WHEN Kind = 'fact_conflict'        THEN 1 ELSE 0 END) AS FactConflicts,
                  SUM(CASE WHEN Kind = 'recognition_flag'     THEN 1 ELSE 0 END) AS RecognitionFlags,
                  SUM(CASE WHEN Kind = 'objection'            THEN 1 ELSE 0 END) AS Objections,
                  SUM(CASE WHEN Kind = 'risk'                 THEN 1 ELSE 0 END) AS Risks,
                  SUM(CASE WHEN Kind = 'sensitive_data'       THEN 1 ELSE 0 END) AS SensitiveData,
                  SUM(CASE WHEN Kind = 'commitment'           THEN 1 ELSE 0 END) AS Commitments,
                  SUM(CASE WHEN Kind = 'unanswered_question'  THEN 1 ELSE 0 END) AS UnansweredQuestions
           FROM dbo.CallAnalysisIssue GROUP BY CallSid) i ON i.CallSid = a.CallSid;
GO
