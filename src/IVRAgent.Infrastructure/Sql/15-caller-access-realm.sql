-- One phone number can be a caller of more than one client database: add the REALM to dbo.CallerAccess. Run in the "Call Agent" database. Safe to run again.
--
-- Until now every row of dbo.CallerAccess was a user of the one client database (ConnectionStrings:Projects). A second database (ConnectionStrings:Sales, key 4) has its own users, so
-- the same number may be a user in each. The realm is the NAME OF THE CONNECTION the flow reads (the name a flow writes as "connection"): "Projects" or "Sales".
--
--   Realm       the connection name of the database the user belongs to. Existing rows become "Projects" (the default), so the flows that exist keep working unchanged.
--   ProjectsUserId   (unchanged, the name is historical) the user's id in that database: a GUID (aspnet_Users.UserId, or Users.Net_UserID for Sales)
--
-- One ACTIVE row per number AND realm: a number shared by two users of the same database is still never recognised.
-- Flows must say which realm they ask for: ... WHERE a.IsActive = 1 AND a.Realm = 'Sales' AND a.Last10 = ...
-- To add a caller by hand (in sqlcmd use -I, or start with SET QUOTED_IDENTIFIER ON: the filtered index needs it):
--   DECLARE @salt uniqueidentifier = NEWID();
--   INSERT dbo.CallerAccess (Realm, ProjectsUserId, Last10, Salt, PassHash) VALUES ('Sales', '<the user id>', '5550107012', @salt, HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), @salt), N'<the passcode>')));

SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.CallerAccess', N'U') IS NULL
    RAISERROR('dbo.CallerAccess does not exist: run 08-caller-access.sql first', 16, 1);
GO

-- the new column; the rows that exist belong to the first database
IF OBJECT_ID(N'dbo.CallerAccess', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CallerAccess', N'Realm') IS NULL
ALTER TABLE dbo.CallerAccess ADD Realm varchar(30) NOT NULL CONSTRAINT DF_CallerAccess_Realm DEFAULT ('Projects') WITH VALUES;
GO

-- one active row per number and realm (it replaces the one-per-number index)
IF OBJECT_ID(N'dbo.CallerAccess', N'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CallerAccess_Realm_Last10_Active' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
CREATE UNIQUE INDEX UX_CallerAccess_Realm_Last10_Active ON dbo.CallerAccess (Realm, Last10) WHERE IsActive = 1;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CallerAccess_Last10_Active' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
   AND EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_CallerAccess_Realm_Last10_Active' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
DROP INDEX UX_CallerAccess_Last10_Active ON dbo.CallerAccess;
GO

-- a user is found by realm and id when the passcode is checked
IF OBJECT_ID(N'dbo.CallerAccess', N'U') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallerAccess_Realm_ProjectsUserId' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
CREATE INDEX IX_CallerAccess_Realm_ProjectsUserId ON dbo.CallerAccess (Realm, ProjectsUserId);
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallerAccess_ProjectsUserId' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
   AND EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CallerAccess_Realm_ProjectsUserId' AND object_id = OBJECT_ID(N'dbo.CallerAccess'))
DROP INDEX IX_CallerAccess_ProjectsUserId ON dbo.CallerAccess;
GO
