-- The 17 tables of IVR_SampleDb. Run in the IVR_SampleDb database (sqlcmd -d IVR_SampleDb -I). Safe to run again: a table that exists is left as it is.
--
-- Same table and column names and types as the real projects database for what the flows read; the real tables have many more columns, which nothing here uses.
-- What the flows read (Flows/tracking_desk.flow.json and the recognise-caller query of the other flows):
--   user      aspnet_Users, aspnet_Profile (first name, last name and user group are packed into one text; the flows unpack it)
--   projects  tblProjects (AdministratorID: the user who administers it), tblProjectStatus, tblProjectUserGroups (the projects of a user group), tblUserCompanies (the group)
--   equipment tblProjectEquipment, tblClientEquipmentCategories, tblProjectLevels (CurrentLevel is the level the equipment has reached; NULL: none yet)
--   assets    Assets, AssetCategory
--   tests     tblProjectScripts (a test definition at a level), tblTestData (a test of a piece of equipment), tblAssetTestData (a test of an asset); dSigned NULL: not signed yet
--   issues    tblDeficiency, tblDeficiencyStatus, tblDeficiencyCategory
-- Not here on purpose: staging and import tables, logs and audit, login tables, the other membership tables, templates, geo, documents, and tblAssetTestDataItem (992,524 rows).
-- CurrentLevel is decimal(18,0) as in the real table (the flows compare it with tblProjectLevels.lPLevelID), so it has no foreign key.

-- ── users ─────────────────────────────────────────────────────────────────

IF OBJECT_ID(N'dbo.aspnet_Users', N'U') IS NULL
CREATE TABLE dbo.aspnet_Users
(
    UserId           uniqueidentifier NOT NULL CONSTRAINT PK_aspnet_Users PRIMARY KEY,
    UserName         nvarchar(256)    NOT NULL,
    LoweredUserName  nvarchar(256)    NOT NULL,
    LastActivityDate datetime         NOT NULL CONSTRAINT DF_aspnet_Users_LastActivityDate DEFAULT (GETUTCDATE())
);
GO

-- PropertyNames and PropertyValuesString are ASP.NET's packed profile: "FirstName:S:0:5:LastName:S:5:4:UserGroupID:S:9:...:" names, with their start and length in the values.
IF OBJECT_ID(N'dbo.aspnet_Profile', N'U') IS NULL
CREATE TABLE dbo.aspnet_Profile
(
    UserId               uniqueidentifier NOT NULL CONSTRAINT PK_aspnet_Profile PRIMARY KEY,
    PropertyNames        ntext            NOT NULL,
    PropertyValuesString ntext            NOT NULL,
    PropertyValuesBinary image            NOT NULL,
    LastUpdatedDate      datetime         NOT NULL CONSTRAINT DF_aspnet_Profile_LastUpdatedDate DEFAULT (GETUTCDATE()),
    CONSTRAINT FK_aspnet_Profile_aspnet_Users FOREIGN KEY (UserId) REFERENCES dbo.aspnet_Users (UserId)
);
GO

-- ── projects ──────────────────────────────────────────────────────────────

IF OBJECT_ID(N'dbo.tblProjectStatus', N'U') IS NULL
CREATE TABLE dbo.tblProjectStatus
(
    lProjectStatusID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjectStatus PRIMARY KEY,
    ProjectStatus    nvarchar(50)      NOT NULL
);
GO

-- a user group is how the real database links people to projects (the caller is never told about groups)
IF OBJECT_ID(N'dbo.tblUserCompanies', N'U') IS NULL
CREATE TABLE dbo.tblUserCompanies
(
    lUserGroupID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblUserCompanies PRIMARY KEY,
    sUserGroup   nvarchar(250)     NULL,
    EmailAddress nvarchar(50)      NULL,
    bVendor      bit               NOT NULL CONSTRAINT DF_tblUserCompanies_bVendor DEFAULT (0),
    sPhone       nvarchar(50)      NULL
);
GO

IF OBJECT_ID(N'dbo.tblProjects', N'U') IS NULL
CREATE TABLE dbo.tblProjects
(
    lProjectID          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjects PRIMARY KEY,
    sProjectID          varchar(50)       NOT NULL,    -- the project's name, as people say it
    lClientID           int               NULL,        -- empty in the real data
    tProjectDescription varchar(max)      NULL,
    lProjectStatusID    int               NULL,
    dStartDate          datetime          NULL,
    bArchive            bit               NULL,        -- 1: never told to a caller
    dDateEntered        datetime          NULL,
    AdministratorID     uniqueidentifier  NULL,        -- aspnet_Users.UserId of the user who administers the project
    CONSTRAINT FK_tblProjects_tblProjectStatus FOREIGN KEY (lProjectStatusID) REFERENCES dbo.tblProjectStatus (lProjectStatusID)
);
GO

IF OBJECT_ID(N'dbo.tblProjectUserGroups', N'U') IS NULL
CREATE TABLE dbo.tblProjectUserGroups
(
    lProjectGroupID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjectUserGroups PRIMARY KEY,
    lProjectID      int               NULL,
    lUserGroupID    int               NULL,
    CONSTRAINT FK_tblProjectUserGroups_tblProjects FOREIGN KEY (lProjectID) REFERENCES dbo.tblProjects (lProjectID),
    CONSTRAINT FK_tblProjectUserGroups_tblUserCompanies FOREIGN KEY (lUserGroupID) REFERENCES dbo.tblUserCompanies (lUserGroupID)
);
GO

-- ── levels, categories, equipment ─────────────────────────────────────────

IF OBJECT_ID(N'dbo.tblProjectLevels', N'U') IS NULL
CREATE TABLE dbo.tblProjectLevels
(
    lPLevelID  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjectLevels PRIMARY KEY,
    sLevel     varchar(50)       NULL,    -- "Level 1" ...
    lProjectID int               NULL,
    lOrder     int               NULL,
    CONSTRAINT FK_tblProjectLevels_tblProjects FOREIGN KEY (lProjectID) REFERENCES dbo.tblProjects (lProjectID)
);
GO

IF OBJECT_ID(N'dbo.tblClientEquipmentCategories', N'U') IS NULL
CREATE TABLE dbo.tblClientEquipmentCategories
(
    lCEquipmentCategoryID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblClientEquipmentCategories PRIMARY KEY,
    sCategory             varchar(50)       NULL
);
GO

IF OBJECT_ID(N'dbo.tblProjectEquipment', N'U') IS NULL
CREATE TABLE dbo.tblProjectEquipment
(
    lProjectEquipmentID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjectEquipment PRIMARY KEY,
    lProjectID          int               NULL,
    lPECategoryID       int               NULL,
    sName               varchar(250)      NULL,
    sDescription        varchar(max)      NULL,
    sTag                varchar(50)       NULL,
    sSerialNo           varchar(50)       NULL,
    sModel              nvarchar(50)      NULL,
    sSN                 nvarchar(50)      NULL,
    CurrentLevel        decimal(18,0)     NULL,    -- tblProjectLevels.lPLevelID of the level reached; NULL: no level yet
    CONSTRAINT FK_tblProjectEquipment_tblProjects FOREIGN KEY (lProjectID) REFERENCES dbo.tblProjects (lProjectID),
    CONSTRAINT FK_tblProjectEquipment_Category FOREIGN KEY (lPECategoryID) REFERENCES dbo.tblClientEquipmentCategories (lCEquipmentCategoryID)
);
GO

-- ── assets ────────────────────────────────────────────────────────────────

IF OBJECT_ID(N'dbo.AssetCategory', N'U') IS NULL
CREATE TABLE dbo.AssetCategory
(
    AssetCategoryID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AssetCategory PRIMARY KEY,
    Category        nvarchar(255)     NOT NULL,
    CreatedDate     datetime          NOT NULL CONSTRAINT DF_AssetCategory_CreatedDate DEFAULT (GETUTCDATE()),
    CreatedBy       nvarchar(100)     NOT NULL CONSTRAINT DF_AssetCategory_CreatedBy DEFAULT (N'seed')
);
GO

IF OBJECT_ID(N'dbo.Assets', N'U') IS NULL
CREATE TABLE dbo.Assets
(
    AssetID             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Assets PRIMARY KEY,
    Description         nvarchar(max)     NULL,
    IsActive            bit               NOT NULL CONSTRAINT DF_Assets_IsActive DEFAULT (1),
    AssetCategoryID     int               NULL,
    ProjectID           int               NOT NULL,
    lProjectEquipmentID int               NULL,
    CONSTRAINT FK_Assets_tblProjects FOREIGN KEY (ProjectID) REFERENCES dbo.tblProjects (lProjectID),
    CONSTRAINT FK_Assets_AssetCategory FOREIGN KEY (AssetCategoryID) REFERENCES dbo.AssetCategory (AssetCategoryID),
    CONSTRAINT FK_Assets_tblProjectEquipment FOREIGN KEY (lProjectEquipmentID) REFERENCES dbo.tblProjectEquipment (lProjectEquipmentID)
);
GO

-- ── tests ─────────────────────────────────────────────────────────────────

IF OBJECT_ID(N'dbo.tblProjectScripts', N'U') IS NULL
CREATE TABLE dbo.tblProjectScripts
(
    lProjectScriptID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblProjectScripts PRIMARY KEY,
    lProjectID       int               NULL,
    lPLevelID        int               NULL,
    chrTitle         nvarchar(4000)    NULL,    -- the test's title
    lOrder           int               NULL,
    CONSTRAINT FK_tblProjectScripts_tblProjects FOREIGN KEY (lProjectID) REFERENCES dbo.tblProjects (lProjectID),
    CONSTRAINT FK_tblProjectScripts_tblProjectLevels FOREIGN KEY (lPLevelID) REFERENCES dbo.tblProjectLevels (lPLevelID)
);
GO

IF OBJECT_ID(N'dbo.tblTestData', N'U') IS NULL
CREATE TABLE dbo.tblTestData
(
    lTestDataID      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblTestData PRIMARY KEY,
    lProjectScriptID int               NULL,
    lPEquipmentID    int               NULL,
    datTestDate      datetime          NULL,
    dSigned          datetime          NULL,    -- NULL: not signed yet
    CONSTRAINT FK_tblTestData_tblProjectScripts FOREIGN KEY (lProjectScriptID) REFERENCES dbo.tblProjectScripts (lProjectScriptID),
    CONSTRAINT FK_tblTestData_tblProjectEquipment FOREIGN KEY (lPEquipmentID) REFERENCES dbo.tblProjectEquipment (lProjectEquipmentID)
);
GO

IF OBJECT_ID(N'dbo.tblAssetTestData', N'U') IS NULL
CREATE TABLE dbo.tblAssetTestData
(
    lAssetTestDataID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblAssetTestData PRIMARY KEY,
    lProjectScriptID int               NOT NULL,
    AssetID          int               NOT NULL,
    datTestDate      datetime          NULL,
    dSigned          datetime          NULL,    -- NULL: not signed yet
    CONSTRAINT FK_tblAssetTestData_tblProjectScripts FOREIGN KEY (lProjectScriptID) REFERENCES dbo.tblProjectScripts (lProjectScriptID),
    CONSTRAINT FK_tblAssetTestData_Assets FOREIGN KEY (AssetID) REFERENCES dbo.Assets (AssetID)
);
GO

-- ── issues ────────────────────────────────────────────────────────────────

IF OBJECT_ID(N'dbo.tblDeficiencyStatus', N'U') IS NULL
CREATE TABLE dbo.tblDeficiencyStatus
(
    DeficiencyStatusID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblDeficiencyStatus PRIMARY KEY,
    Description        varchar(64)       NULL,
    DisplayOrder       int               NULL
);
GO

IF OBJECT_ID(N'dbo.tblDeficiencyCategory', N'U') IS NULL
CREATE TABLE dbo.tblDeficiencyCategory
(
    DeficiencyCategoryID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblDeficiencyCategory PRIMARY KEY,
    Description          nvarchar(100)     NOT NULL,
    DisplayOrder         int               NULL
);
GO

IF OBJECT_ID(N'dbo.tblDeficiency', N'U') IS NULL
CREATE TABLE dbo.tblDeficiency
(
    lDeficiencyID         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_tblDeficiency PRIMARY KEY,
    lProjectID            int               NULL,
    lCategoryID           int               NULL,
    DeficiencyDescription varchar(max)      NULL,
    DeficiencyStatusID    int               NULL,
    datIssueInitiated     datetime          NULL,
    Notes                 nvarchar(max)     NULL,
    CONSTRAINT FK_tblDeficiency_tblProjects FOREIGN KEY (lProjectID) REFERENCES dbo.tblProjects (lProjectID),
    CONSTRAINT FK_tblDeficiency_Status FOREIGN KEY (DeficiencyStatusID) REFERENCES dbo.tblDeficiencyStatus (DeficiencyStatusID),
    CONSTRAINT FK_tblDeficiency_Category FOREIGN KEY (lCategoryID) REFERENCES dbo.tblDeficiencyCategory (DeficiencyCategoryID)
);
GO

-- ── indexes for what every call looks up (the data is small; these keep the joins plain) ──

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblProjects_AdministratorID' AND object_id = OBJECT_ID(N'dbo.tblProjects'))
CREATE INDEX IX_tblProjects_AdministratorID ON dbo.tblProjects (AdministratorID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblProjectUserGroups_lUserGroupID' AND object_id = OBJECT_ID(N'dbo.tblProjectUserGroups'))
CREATE INDEX IX_tblProjectUserGroups_lUserGroupID ON dbo.tblProjectUserGroups (lUserGroupID, lProjectID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblProjectEquipment_lProjectID' AND object_id = OBJECT_ID(N'dbo.tblProjectEquipment'))
CREATE INDEX IX_tblProjectEquipment_lProjectID ON dbo.tblProjectEquipment (lProjectID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Assets_ProjectID' AND object_id = OBJECT_ID(N'dbo.Assets'))
CREATE INDEX IX_Assets_ProjectID ON dbo.Assets (ProjectID, lProjectEquipmentID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblTestData_lPEquipmentID' AND object_id = OBJECT_ID(N'dbo.tblTestData'))
CREATE INDEX IX_tblTestData_lPEquipmentID ON dbo.tblTestData (lPEquipmentID, lProjectScriptID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblAssetTestData_lProjectScriptID' AND object_id = OBJECT_ID(N'dbo.tblAssetTestData'))
CREATE INDEX IX_tblAssetTestData_lProjectScriptID ON dbo.tblAssetTestData (lProjectScriptID, AssetID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_tblDeficiency_lProjectID' AND object_id = OBJECT_ID(N'dbo.tblDeficiency'))
CREATE INDEX IX_tblDeficiency_lProjectID ON dbo.tblDeficiency (lProjectID);
GO
