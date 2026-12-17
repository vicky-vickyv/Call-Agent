-- Web sign-in for the IVRCall operations dashboard. Run in the "Call Agent" database (ConnectionStrings:Data).
-- Safe to run again: the table is created only if it is missing, and the first operator is added only if that email is not already there.
-- Nothing in this script updates or deletes existing rows.
--
-- This table is separate from phone-call authentication:
--   dbo.CallerAccess     caller phone numbers and passcodes (08-caller-access.sql)
--
--   dbo.AppUser          operators who open the dashboard in a browser
--   UserName / Email     either may be typed on the login page
--   Salt                 a random value, part of the hash
--   PassHash             SHA2_256 of the salt (as text) followed by the password. The password itself is never stored.
--                        HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), Salt), N'<password>')).
--                        Use an N'...' literal: a plain '...' literal makes a different hash.
--   IsActive             0 switches an operator off without deleting the row
--
-- To add another operator (in sqlcmd use -I, or start with SET QUOTED_IDENTIFIER ON):
--   DECLARE @salt uniqueidentifier = NEWID();
--   INSERT dbo.AppUser (UserName, Email, DisplayName, Salt, PassHash)
--   VALUES (N'jane', N'jane@example.com', N'Jane', @salt, HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), @salt), N'<password>')));

SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppUser', N'U') IS NULL
CREATE TABLE dbo.AppUser
(
    UserId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppUser PRIMARY KEY,
    UserName    nvarchar(100)     NOT NULL CONSTRAINT UQ_AppUser_UserName UNIQUE,
    Email       nvarchar(200)     NOT NULL CONSTRAINT UQ_AppUser_Email UNIQUE,
    DisplayName nvarchar(200)     NULL,
    Salt        uniqueidentifier  NOT NULL CONSTRAINT DF_AppUser_Salt DEFAULT (NEWID()),
    PassHash    varbinary(32)     NOT NULL,
    IsActive    bit               NOT NULL CONSTRAINT DF_AppUser_IsActive DEFAULT (1),
    CreatedAt   datetime2         NOT NULL CONSTRAINT DF_AppUser_CreatedAt DEFAULT (SYSUTCDATETIME()),
    LastLoginAt datetime2         NULL
);
GO

-- First local operator, added only when this email is not already present.
-- Username: admin    Email: admin@ivrcall.local    Password: IvrCall!2026
IF OBJECT_ID(N'dbo.AppUser', N'U') IS NOT NULL
AND NOT EXISTS (SELECT 1 FROM dbo.AppUser WHERE Email = N'admin@ivrcall.local' OR UserName = N'admin')
BEGIN
    DECLARE @salt uniqueidentifier = NEWID();
    INSERT dbo.AppUser (UserName, Email, DisplayName, Salt, PassHash)
    VALUES (N'admin', N'admin@ivrcall.local', N'Administrator', @salt,
            HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), @salt), N'IvrCall!2026')));
END
GO
