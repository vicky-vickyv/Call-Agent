-- IVR_SampleDb, phase 2: the reference lists, the user groups, and the users with their profiles. Run in IVR_SampleDb after 01-schema.sql (sqlcmd -d IVR_SampleDb -I). Safe to run again: a row
-- that is there (by its id) is left as it is. Projects, levels, equipment, assets, tests and issues come in the next script.
--
-- The words are the real vocabulary of the client's database (statuses, equipment kinds, asset kinds, issue kinds), with the ids it uses; the people, companies and phone numbers
-- are invented: names of invented people, phone numbers in the 555-01xx range set aside for fiction, e-mail addresses on .example (no mail can ever reach a real person).
--
-- The users are the people the test calls are about (the roles they play are in 03-seed-projects.sql, which gives them projects):
--   Daniel Whitaker      owner's admin; administers two projects
--   Priya Raman          electrical contractor; sees projects only through her group
--   Elena Marquez        functional test group; administers one project and sees others through her group
--   Tyler Brooks         construction department; no project at all
--   Hannah Ostrowski     QA/QC; to be switched off as a caller (the number stays on file, inactive)
--   Gregory Patterson    mechanical contractor; his phone number is NOT on file
--   Marcus Odom          electrical contractor, only a first name in the profile (as many real profiles are); not a caller
--   Rachel Nguyen        owner's admin; not a caller
--   Jordan Wells         project administrator of exactly one project (so "the project" is never ambiguous); construction department
-- The ids below are fixed, so the callers (Call Agent database, dbo.CallerAccess) and the projects can point at them, however often this runs.

SET NOCOUNT ON;
GO

-- ── project status (as in the real database) ──────────────────────────────

SET IDENTITY_INSERT dbo.tblProjectStatus ON;
INSERT dbo.tblProjectStatus (lProjectStatusID, ProjectStatus)
SELECT v.id, v.name FROM (VALUES (1000, N'Active'), (1001, N'On Hold'), (1002, N'Complete')) v(id, name)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblProjectStatus s WHERE s.lProjectStatusID = v.id);
SET IDENTITY_INSERT dbo.tblProjectStatus OFF;
GO

-- ── issue status and issue kinds ──────────────────────────────────────────

SET IDENTITY_INSERT dbo.tblDeficiencyStatus ON;
INSERT dbo.tblDeficiencyStatus (DeficiencyStatusID, Description, DisplayOrder)
SELECT v.id, v.name, v.ord FROM (VALUES (1000, 'Open', 1), (1002, 'Pending Verification', 2), (1001, 'Closed', 3)) v(id, name, ord)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblDeficiencyStatus s WHERE s.DeficiencyStatusID = v.id);
SET IDENTITY_INSERT dbo.tblDeficiencyStatus OFF;
GO

SET IDENTITY_INSERT dbo.tblDeficiencyCategory ON;
INSERT dbo.tblDeficiencyCategory (DeficiencyCategoryID, Description, DisplayOrder)
SELECT v.id, v.name, v.ord FROM (VALUES
    (1034, N'N/A', 0),
    (1001, N'Ammeter Missing', 1), (1004, N'Breaker Discrepancy', 1), (1008, N'Damage', 1), (1009, N'Failed Ratio Test', 1), (1011, N'Final Cleaning Required', 1),
    (1014, N'Grounding', 1), (1015, N'Incomplete Wiring', 1), (1016, N'Labelling/ID Incorrect', 1), (1017, N'Lock/Key Missing/Incorrect', 1), (1022, N'Missing Part', 1),
    (1024, N'Missing Settings', 1), (1025, N'Missing Torque Markings', 1), (1027, N'Polarity Issue', 1), (1031, N'Design', 1), (1032, N'Start-up Malfunction', 1),
    (1033, N'Programming', 1), (1035, N'Housekeeping', 1), (1036, N'Display Malfunction', 1), (1037, N'EPMS', 1), (1038, N'PT Failure', 1), (1040, N'Faulty Battery', 1)
) v(id, name, ord)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblDeficiencyCategory c WHERE c.DeficiencyCategoryID = v.id);
SET IDENTITY_INSERT dbo.tblDeficiencyCategory OFF;
GO

-- ── kinds of equipment and of assets ──────────────────────────────────────

SET IDENTITY_INSERT dbo.tblClientEquipmentCategories ON;
INSERT dbo.tblClientEquipmentCategories (lCEquipmentCategoryID, sCategory)
SELECT v.id, v.name FROM (VALUES
    (309, 'DATA HALL POWERBOX'), (311, 'MAINTENANCE POWERBOX'), (310, 'NETWORK POWERBOX'), (271, '480v Main Switchboard'), (258, 'Automatic Transfer Switch'),
    (259, 'Distribution Panelboards'), (303, 'Dry Type Transformers'), (263, 'EM Generator'), (236, 'Batteries'), (273, 'Battery Monitoring and Diagnostic System'),
    (287, 'BOOSTER PUMPS'), (296, 'CIRCULATION PUMPS'), (300, 'Cooling Coil Fans'), (301, 'Condensing Units'), (302, 'Bypass Dampers'), (304, 'Cam-Lok Power Panels'),
    (260, 'Dx Cracs')    -- no equipment of this kind in any project: a category with nothing in it
) v(id, name)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblClientEquipmentCategories c WHERE c.lCEquipmentCategoryID = v.id);
SET IDENTITY_INSERT dbo.tblClientEquipmentCategories OFF;
GO

SET IDENTITY_INSERT dbo.AssetCategory ON;
INSERT dbo.AssetCategory (AssetCategoryID, Category)
SELECT v.id, v.name FROM (VALUES
    (1000, N'Duct Accessories'), (1001, N'Electrical Equipment'), (1002, N'Electrical Fixtures'), (1003, N'Mechanical Control Devices'), (1004, N'Mechanical Equipment'),
    (1005, N'Pipe Accessories'), (1006, N'Pipe Fittings'), (1007, N'Plumbing Fixtures'), (1008, N'Air Terminals'), (1009, N'Communication Devices'), (1010, N'Data Devices')
) v(id, name)
WHERE NOT EXISTS (SELECT 1 FROM dbo.AssetCategory c WHERE c.AssetCategoryID = v.id);
SET IDENTITY_INSERT dbo.AssetCategory OFF;
GO

-- ── user groups: how the real database links people to projects ───────────

SET IDENTITY_INSERT dbo.tblUserCompanies ON;
INSERT dbo.tblUserCompanies (lUserGroupID, sUserGroup, EmailAddress, bVendor, sPhone)
SELECT v.id, v.name, v.mail, 0, v.phone FROM (VALUES
    (1000, N'Mechanical Contractor - Ridgeway Mechanical',                 N'projects@ridgeway-mechanical.example',  N'(225) 555-0118'),
    (1003, N'Electrical Contractor - Northline Electric',                  N'projects@northline-electric.example',   N'(225) 555-0127'),
    (1006, N'Functional Test Group - Commissioning Team',                  N'commissioning@harlow-digital.example',  N'(225) 555-0133'),
    (1007, N'Construction Dept - Site Operations',                         N'siteops@harlow-digital.example',        N'(225) 555-0141'),
    (1009, N'Quality Assurance/Quality Control (QA/QC) Specialists',       N'qaqc@harlow-digital.example',           CAST(NULL AS nvarchar(50))),
    (1100, N'Harlow Digital Admin',                                        N'admin@harlow-digital.example',          N'(225) 555-0156')
) v(id, name, mail, phone)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblUserCompanies g WHERE g.lUserGroupID = v.id);
SET IDENTITY_INSERT dbo.tblUserCompanies OFF;
GO

-- ── users and their profiles ──────────────────────────────────────────────
-- A profile is ASP.NET's packed text: PropertyNames says where each value starts and how long it is ("FirstName:S:0:6:LastName:S:6:8:..."), PropertyValuesString holds the values
-- one after the other. The user group is stored as a small piece of XML, as in the real data. The flows unpack the first name, last name and group from it.

DECLARE @users TABLE (UserId uniqueidentifier, UserName nvarchar(256), FirstName nvarchar(60), LastName nvarchar(60), Alert varchar(5), GroupId int, CellPhone varchar(10));
INSERT @users VALUES
    ('DDD03B3B-6A25-4BBA-91A4-68E94D3E14DA', N'daniel.whitaker@harlow-digital.example',  N'Daniel',   N'Whitaker',  'False', 1100, '2255550142'),
    ('2026DDC8-E4BC-4F81-B038-10F760EC4FC2', N'priya.raman@northline-electric.example',  N'Priya',    N'Raman',     'True',  1003, '2255550163'),
    ('DA4D0A4B-DB52-46C1-8D5D-2AE21F5F4104', N'elena.marquez@harlow-digital.example',    N'Elena',    N'Marquez',   'False', 1006, '5045550178'),
    ('0B53FE11-80F9-453A-A09F-57E0E4F79939', N'tyler.brooks@harlow-digital.example',     N'Tyler',    N'Brooks',    'False', 1007, '2255550184'),
    ('EF6A9E98-11D5-45CC-893F-641C9C5BCF79', N'hostrowski',                               N'Hannah',   N'Ostrowski', 'True',  1009, '5045550191'),
    ('65A6DD81-4A68-45C4-87BB-7DDE85915381', N'gpatterson@ridgeway-mechanical.example',  N'Gregory',  N'Patterson', 'False', 1000, '2255550105'),
    ('DA15315C-1870-4B08-9A1C-D8D8F8EB618C', N'modom',                                    N'Marcus',   N'',          'False', 1003, ''),
    ('90B6349A-D512-42D8-B4A5-62DAC25A7E41', N'rnguyen@harlow-digital.example',          N'Rachel',   N'Nguyen',    'True',  1100, ''),
    ('5D335B80-8642-4756-B9FA-17E22709DA25', N'jordan.wells@harlow-digital.example',     N'Jordan',    N'Wells',    'False', 1007, '2255550119');

INSERT dbo.aspnet_Users (UserId, UserName, LoweredUserName)
SELECT u.UserId, u.UserName, LOWER(u.UserName) FROM @users u WHERE NOT EXISTS (SELECT 1 FROM dbo.aspnet_Users x WHERE x.UserId = u.UserId);

;WITH packed AS
(
    SELECT u.UserId, u.FirstName, u.LastName, u.Alert, u.CellPhone,
           N'<?xml version="1.0" encoding="utf-16"?>' + CHAR(13) + CHAR(10) + N'<int>' + CAST(u.GroupId AS nvarchar(10)) + N'</int>' AS GroupXml
    FROM @users u
),
sized AS
(
    SELECT p.*, LEN(p.FirstName) AS f, LEN(p.LastName) AS l, LEN(p.Alert) AS a, LEN(p.GroupXml) AS g, LEN(p.CellPhone) AS c FROM packed p
)
INSERT dbo.aspnet_Profile (UserId, PropertyNames, PropertyValuesString, PropertyValuesBinary)
SELECT s.UserId,
       N'WorkPhone:S:0:0:FirstName:S:0:' + CAST(s.f AS nvarchar(10)) + N':LastName:S:' + CAST(s.f AS nvarchar(10)) + N':' + CAST(s.l AS nvarchar(10))
       + N':IssueAssignmentAlert:S:' + CAST(s.f + s.l AS nvarchar(10)) + N':' + CAST(s.a AS nvarchar(10))
       + N':UserGroupID:S:' + CAST(s.f + s.l + s.a AS nvarchar(10)) + N':' + CAST(s.g AS nvarchar(10))
       + N':TextMsgAddress:S:' + CAST(s.f + s.l + s.a + s.g AS nvarchar(10)) + N':0'
       + N':CellPhone:S:' + CAST(s.f + s.l + s.a + s.g AS nvarchar(10)) + N':' + CAST(s.c AS nvarchar(10)) + N':',
       s.FirstName + s.LastName + s.Alert + s.GroupXml + s.CellPhone,
       0x
FROM sized s
WHERE NOT EXISTS (SELECT 1 FROM dbo.aspnet_Profile x WHERE x.UserId = s.UserId);
GO
