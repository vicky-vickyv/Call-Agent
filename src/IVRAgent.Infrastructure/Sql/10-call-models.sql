-- Which model answered: the model of each request in dbo.CallStep, and the model(s) of the call in dbo.CallHistory. Run after 06-call-turns-and-steps.sql. Safe to run
-- again. Until it has run, the application saves every row without these columns (it asks the table which columns it has, once).
--
--   dbo.CallStep.Model        llm_request: the model the response named (gpt-5.4-mini-...), else the one the request went to; NULL for the other steps
--   dbo.CallHistory.LlmModel  the models of the call's requests, comma-separated (one, unless the model was changed during the call)

IF COL_LENGTH(N'dbo.CallStep', N'Model') IS NULL
ALTER TABLE dbo.CallStep ADD Model varchar(60) NULL;
GO

IF COL_LENGTH(N'dbo.CallHistory', N'LlmModel') IS NULL
ALTER TABLE dbo.CallHistory ADD LlmModel varchar(100) NULL;
GO
