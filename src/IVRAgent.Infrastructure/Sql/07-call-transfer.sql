-- A call that was passed to a person (key 3 of the menu): who it went to, when, how the ring ended and how long the person talked to the caller. Run after
-- 05-call-history.sql. Safe to run again. The application writes these columns only for a call that was passed on, so a database without them still saves every
-- other call; run this BEFORE the first transfer is tried, or the row of that call is not saved.
--
--   TransferTarget   the label of the transfer in Agent:Transfers (for example "marketing/BD"): never the phone number
--   TransferOutcome  Twilio's DialCallStatus: completed (the person answered and the call ended), no-answer, busy, failed, canceled. NULL: Twilio never reported the ring.
--   TransferSeconds  how long the person talked to the caller (Twilio's DialCallDuration); 0 or NULL when nobody answered
--   TransferAtMs     when the caller was passed on, in milliseconds from the start of the audio stream
--
-- The row of a passed-on call is written when the ring's result arrives (or after Agent:TransferWaitMs), not when the audio stream ends: EndedBy is "transferred".

IF COL_LENGTH(N'dbo.CallHistory', N'TransferTarget') IS NULL
ALTER TABLE dbo.CallHistory ADD
    TransferTarget   nvarchar(100)  NULL,
    TransferOutcome  varchar(20)    NULL,
    TransferSeconds  int            NULL,
    TransferAtMs     bigint         NULL;
GO
