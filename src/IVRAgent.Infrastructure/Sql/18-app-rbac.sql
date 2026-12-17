-- Dashboard roles for operators in dbo.AppUser. Run in the "Call Agent" database (ConnectionStrings:Data).
-- Safe to run again: tables and grants are created only when missing.
--
-- AppRole / AppPermission / AppRolePermission describe who may open which console page.
-- AppUser.RoleId points at one role. Null means the account has no role and no permissions.
-- A new operator is inserted without a role. Set User (or a later role) explicitly:
--   UPDATE dbo.AppUser
--   SET RoleId = (SELECT RoleId FROM dbo.AppRole WHERE Name = N'User')
--   WHERE Email = N'person@example.com';
--
-- The first time any operator still has no role, this script assigns Admin only to
-- admin@ivrcall.local and User to every other existing account. Later runs do not
-- give User to accounts that were left without a role on purpose.
-- Sign in again after this script. An older cookie has no permission claims.

SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppRole', N'U') IS NULL
CREATE TABLE dbo.AppRole
(
    RoleId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppRole PRIMARY KEY,
    Name        nvarchar(50)      NOT NULL CONSTRAINT UQ_AppRole_Name UNIQUE,
    Description nvarchar(200)     NULL
);
GO

IF OBJECT_ID(N'dbo.AppPermission', N'U') IS NULL
CREATE TABLE dbo.AppPermission
(
    PermissionId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppPermission PRIMARY KEY,
    [Key]        nvarchar(80)      NOT NULL CONSTRAINT UQ_AppPermission_Key UNIQUE,
    Description  nvarchar(200)     NULL
);
GO

IF OBJECT_ID(N'dbo.AppRolePermission', N'U') IS NULL
CREATE TABLE dbo.AppRolePermission
(
    RoleId       int NOT NULL,
    PermissionId int NOT NULL,
    CONSTRAINT PK_AppRolePermission PRIMARY KEY (RoleId, PermissionId),
    CONSTRAINT FK_AppRolePermission_AppRole FOREIGN KEY (RoleId) REFERENCES dbo.AppRole (RoleId),
    CONSTRAINT FK_AppRolePermission_AppPermission FOREIGN KEY (PermissionId) REFERENCES dbo.AppPermission (PermissionId)
);
GO

IF COL_LENGTH(N'dbo.AppUser', N'RoleId') IS NULL
    ALTER TABLE dbo.AppUser ADD RoleId int NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_AppUser_AppRole')
    ALTER TABLE dbo.AppUser ADD CONSTRAINT FK_AppUser_AppRole
        FOREIGN KEY (RoleId) REFERENCES dbo.AppRole (RoleId);
GO

MERGE dbo.AppRole AS t
USING (VALUES
    (N'Admin', N'All console pages and setup'),
    (N'User',  N'Overview, call history, web phone, appointments, and leads')
) AS s (Name, Description)
ON t.Name = s.Name
WHEN NOT MATCHED THEN INSERT (Name, Description) VALUES (s.Name, s.Description);
GO

MERGE dbo.AppPermission AS t
USING (VALUES
    (N'page.overview',     N'Overview'),
    (N'page.calls',        N'Call history'),
    (N'page.webphone',     N'Web phone'),
    (N'page.appointments', N'Appointments'),
    (N'page.leads',        N'Leads and requests'),
    (N'page.analytics',    N'AI analytics'),
    (N'page.insights',     N'Conversation insights'),
    (N'page.performance',  N'Call performance'),
    (N'page.jobs',         N'Post-call processing'),
    (N'page.knowledge',    N'Knowledge and data'),
    (N'page.admin',        N'Users and access'),
    (N'setup.manage',      N'Setup, secrets status, and Swagger')
) AS s ([Key], Description)
ON t.[Key] = s.[Key]
WHEN NOT MATCHED THEN INSERT ([Key], Description) VALUES (s.[Key], s.Description);
GO

INSERT dbo.AppRolePermission (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM dbo.AppRole r
CROSS JOIN dbo.AppPermission p
WHERE r.Name = N'Admin'
  AND NOT EXISTS (
      SELECT 1 FROM dbo.AppRolePermission x
      WHERE x.RoleId = r.RoleId AND x.PermissionId = p.PermissionId);

INSERT dbo.AppRolePermission (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM dbo.AppRole r
JOIN dbo.AppPermission p ON p.[Key] IN (
    N'page.overview', N'page.calls', N'page.webphone', N'page.appointments', N'page.leads')
WHERE r.Name = N'User'
  AND NOT EXISTS (
      SELECT 1 FROM dbo.AppRolePermission x
      WHERE x.RoleId = r.RoleId AND x.PermissionId = p.PermissionId);
GO

-- One-time backfill of accounts that already exist. Skipped once any account has a role,
-- so a later operator inserted with RoleId NULL stays without permissions.
IF NOT EXISTS (SELECT 1 FROM dbo.AppUser WHERE RoleId IS NOT NULL)
BEGIN
    UPDATE u
    SET RoleId = CASE WHEN LOWER(u.Email) = N'admin@ivrcall.local' THEN adminRole.RoleId ELSE userRole.RoleId END
    FROM dbo.AppUser u
    CROSS JOIN dbo.AppRole adminRole
    CROSS JOIN dbo.AppRole userRole
    WHERE adminRole.Name = N'Admin' AND userRole.Name = N'User';
END
GO

-- The known console administrator, if that row is still unassigned (for example the seed ran after this script).
UPDATE u
SET RoleId = r.RoleId
FROM dbo.AppUser u
JOIN dbo.AppRole r ON r.Name = N'Admin'
WHERE LOWER(u.Email) = N'admin@ivrcall.local' AND u.RoleId IS NULL;
GO
