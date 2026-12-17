-- The dashboard's follow-up board: one row per call a person marked as new, contacted or done (a call with no row is New). Safe to run again.
-- The table's name is the setting Agent:Leads:Table. If the table already exists (it was made by hand before this script), nothing here changes it:
-- check that it has these columns, which are the ones the dashboard reads and writes.

IF OBJECT_ID(N'dbo.LeadFollowUp') IS NULL
CREATE TABLE dbo.LeadFollowUp
(
    CallSid   varchar(64)   NOT NULL CONSTRAINT PK_LeadFollowUp PRIMARY KEY,
    Status    varchar(20)   NOT NULL CONSTRAINT DF_LeadFollowUp_Status DEFAULT ('new'),   -- new | contacted | done
    HandledBy nvarchar(200) NULL,                                                         -- the operator who marked it
    Note      nvarchar(500) NULL,
    UpdatedAt datetime2     NOT NULL CONSTRAINT DF_LeadFollowUp_UpdatedAt DEFAULT (SYSUTCDATETIME())
);
GO
