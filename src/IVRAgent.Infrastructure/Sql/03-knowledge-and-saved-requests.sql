-- The table the agent uses for itself. Run first (the scripts 01, 02 and 04 of the old sample were removed on 2026-11-17). Safe to run again.
-- (What the agent may say about the company is no longer a table: it is the "knowledge" text in each flow file. The old dbo.KnowledgeFact is not used.)
--
--   dbo.AgentRequest   where a flow saves what it takes on a call ("completion.save"): the generic table of the common executor.
--                      The shipped flow takes none; a flow that does says its columns in the flow file.

IF OBJECT_ID(N'dbo.AgentRequest') IS NULL
CREATE TABLE dbo.AgentRequest
(
    RequestId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AgentRequest PRIMARY KEY,
    CompanyId     varchar(50)    NULL,
    Flow          varchar(50)    NOT NULL,           -- which desk took it
    Kind          varchar(50)    NOT NULL,           -- 'message', 'appointment_request' ...
    SubmissionId  varchar(80)    NULL,               -- the id of the JSON file in submissions/
    CallSid       varchar(50)    NULL,
    CallerNumber  varchar(50)    NULL,
    CustomerName  nvarchar(200)  NULL,
    Phone         nvarchar(50)   NULL,
    Reason        nvarchar(500)  NULL,
    PreferredTime nvarchar(200)  NULL,
    Status        varchar(30)    NOT NULL CONSTRAINT DF_AgentRequest_Status DEFAULT ('new'),   -- new | contacted | done (staff change it)
    Notes         nvarchar(500)  NULL,               -- staff notes the agent may read back to the caller
    CreatedAt     datetime2      NOT NULL CONSTRAINT DF_AgentRequest_CreatedAt DEFAULT (SYSUTCDATETIME())
);
GO
