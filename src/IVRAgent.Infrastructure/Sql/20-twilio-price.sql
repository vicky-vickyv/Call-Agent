-- What Twilio really charged for a call (its own price for the call, the leg to a person and the dev phone's browser leg), written a few minutes after the call by the
-- post-call stage "twilio_price". The call's EstimatedCostUsd is then corrected: the estimate for those minutes is replaced by this price (the media stream and the
-- recording stay estimates, they are not part of a call's price). NULL: not known (yet, or Twilio gave no price). Run after 05-call-history.sql. Safe to run again.
IF COL_LENGTH(N'dbo.CallHistory', N'TwilioPriceUsd') IS NULL
ALTER TABLE dbo.CallHistory ADD TwilioPriceUsd decimal(10,5) NULL;
