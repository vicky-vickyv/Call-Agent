SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- One customer (Lead) and one qualifying call (LeadRequest). Safe to run again.
-- The names are the settings Agent:Leads:LeadTable and Agent:Leads:RequestTable.
-- LeadFollowUp is left as it is: the board still reads a follow-up row when one exists.

IF OBJECT_ID(N'dbo.Lead') IS NULL
CREATE TABLE dbo.Lead
(
    LeadId       uniqueidentifier NOT NULL CONSTRAINT PK_Lead PRIMARY KEY,
    PhoneKey     varchar(32)      NULL,                 -- digits of the full number; empty when the number cannot be grouped
    PhoneDisplay varchar(40)      NULL,                 -- the masked number the card shows
    DisplayName  nvarchar(200)    NULL,                 -- the latest review name, when there is one
    CreatedAt    datetime2(3)     NOT NULL CONSTRAINT DF_Lead_CreatedAt DEFAULT (SYSUTCDATETIME()),
    UpdatedAt    datetime2(3)     NOT NULL CONSTRAINT DF_Lead_UpdatedAt DEFAULT (SYSUTCDATETIME())
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Lead_PhoneKey' AND object_id = OBJECT_ID(N'dbo.Lead'))
    CREATE UNIQUE INDEX UX_Lead_PhoneKey ON dbo.Lead(PhoneKey) WHERE PhoneKey IS NOT NULL;
GO

IF OBJECT_ID(N'dbo.LeadRequest') IS NULL
CREATE TABLE dbo.LeadRequest
(
    LeadRequestId uniqueidentifier  NOT NULL CONSTRAINT PK_LeadRequest PRIMARY KEY,
    LeadId        uniqueidentifier  NOT NULL,
    CallSid       varchar(64)       NOT NULL,
    RequestedAt   datetimeoffset(0) NOT NULL,
    Priority      varchar(10)       NOT NULL,           -- high | medium | low | request
    Reason        nvarchar(2000)    NOT NULL,
    Status        varchar(20)       NOT NULL CONSTRAINT DF_LeadRequest_Status DEFAULT ('new'),   -- new | contacted | done
    HandledBy     nvarchar(200)     NULL,
    Note          nvarchar(500)     NULL,
    UpdatedAt     datetime2(3)      NOT NULL CONSTRAINT DF_LeadRequest_UpdatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT FK_LeadRequest_Lead FOREIGN KEY (LeadId) REFERENCES dbo.Lead (LeadId),
    CONSTRAINT UQ_LeadRequest_CallSid UNIQUE (CallSid),
    CONSTRAINT FK_LeadRequest_CallHistory FOREIGN KEY (CallSid) REFERENCES dbo.CallHistory (CallSid) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LeadRequest_LeadId_RequestedAt' AND object_id = OBJECT_ID(N'dbo.LeadRequest'))
    CREATE INDEX IX_LeadRequest_LeadId_RequestedAt ON dbo.LeadRequest (LeadId, RequestedAt DESC);
GO
