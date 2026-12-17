-- Who may call and prove it: the application's OWN list of callers, one row per phone number. Run in the "Call Agent" database. Safe to run again.
--
-- The client's real database (read only, ConnectionStrings:Projects) has the users, but no phone number and no passcode for any of them. This table is the missing link, and
-- nothing more: it holds the number, the user's id in the real database, and the passcode as a salted hash. NO copy of the user's data: the name and the projects are always
-- read live from the real database.
--
--   ProjectsUserId   the user's id in the real database (aspnet_Users.UserId). No foreign key: it is another database.
--   Last10      the phone number the user calls from, last 10 digits (the same rule as the number of an incoming call: spaces, dashes, brackets and + are ignored)
--   Salt        a random value, part of the hash
--   PassHash    SHA2_256 of the salt (as text) followed by the passcode: HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), Salt), @passcode)). The passcode itself is never stored.
--               The application sends the passcode as NVARCHAR, so a hash made by hand must use an N'...' literal: with a plain '...' literal the hash differs and the caller never verifies.
--   IsActive    0 switches a caller off without deleting the row
--
-- One ACTIVE row per number: a number shared by two users is never recognised (the caller stays unknown), because the agent must not guess who is calling.
-- To add a caller by hand (in sqlcmd use -I, or start with SET QUOTED_IDENTIFIER ON: the filtered index needs it; the application's own connection has it on):
-- (the passcode is typed here once, and only its hash is kept)
--   DECLARE @salt uniqueidentifier = NEWID();
--   INSERT dbo.CallerAccess (ProjectsUserId, Last10, Salt, PassHash) VALUES ('<the user id>', '5550107012', @salt, HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), @salt), N'<the passcode>')));

-- a filtered index needs this setting, and sqlcmd starts with it off
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.CallerAccess', N'U') IS NULL
CREATE TABLE dbo.CallerAccess
(
    CallerAccessId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CallerAccess PRIMARY KEY,
    ProjectsUserId       uniqueidentifier  NOT NULL,
    Last10          varchar(10)       NOT NULL,
    Salt            uniqueidentifier  NOT NULL,
    PassHash        varbinary(32)     NOT NULL,
    IsActive        bit               NOT NULL CONSTRAINT DF_CallerAccess_IsActive DEFAULT 1,
    CreatedAt       datetime2         NOT NULL CONSTRAINT DF_CallerAccess_CreatedAt DEFAULT SYSUTCDATETIME(),
    CONSTRAINT CK_CallerAccess_Last10 CHECK (LEN(Last10) = 10 AND Last10 NOT LIKE '%[^0-9]%')
);
GO

-- the number is looked up on every call
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CallerAccess_Last10_Active' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
CREATE UNIQUE INDEX UX_CallerAccess_Last10_Active ON dbo.CallerAccess (Last10) WHERE IsActive = 1;
GO

-- a user is found by id when the passcode is checked
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallerAccess_ProjectsUserId' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
CREATE INDEX IX_CallerAccess_ProjectsUserId ON dbo.CallerAccess (ProjectsUserId);
GO
