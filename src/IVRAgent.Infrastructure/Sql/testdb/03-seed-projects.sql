-- IVR_SampleDb, phase 3a: the projects, their levels, which user groups may see them, and the tests every project has. Run in IVR_SampleDb after 02-seed-reference-and-users.sql
-- (sqlcmd -d IVR_SampleDb -I). Safe to run again: a row that is there (by its id, or its pair) is left as it is.
--
-- Four projects of an invented owner ("Harlow"), named like real sites. Cedar Ridge and Cedar Point sound alike on purpose (a phone line mishears one for the other):
--   1201 Harlow Cedar Ridge   Active    administrator: Daniel Whitaker
--   1202 Harlow Cedar Point   Active    administrator: Daniel Whitaker
--   1203 Harlow Oak Hollow    On Hold   administrator: Jordan Wells
--   1204 Harlow Pine Bluff    Complete  ARCHIVED (never told to a caller); administrator: Elena Marquez
-- Who sees what (a user sees the projects they administer plus those of their user group, archived ones never):
--   Daniel Whitaker     2  Cedar Ridge (as administrator and, through the owner group, a second time: counted once) and Cedar Point
--   Priya Raman         3  Cedar Ridge, Cedar Point, Oak Hollow (through the electrical contractor group); Marcus Odom the same
--   Elena Marquez       3  the same three through the functional test group; the archived project she administers is not counted
--   Hannah Ostrowski    3  the same three through the QA/QC group
--   Gregory Patterson   2  Cedar Point and Oak Hollow (mechanical contractor group)
--   Rachel Nguyen       1  Cedar Ridge (owner group)
--   Jordan Wells        1  Oak Hollow only, as administrator: the one project a caller never has to choose between
--   Tyler Brooks        0  nothing at all

SET NOCOUNT ON;
GO

-- ── the projects ──────────────────────────────────────────────────────────

SET IDENTITY_INSERT dbo.tblProjects ON;
INSERT dbo.tblProjects (lProjectID, sProjectID, lClientID, tProjectDescription, lProjectStatusID, dStartDate, bArchive, dDateEntered, AdministratorID)
SELECT v.id, v.name, NULL, v.descr, v.status, v.started, v.archived, v.entered, v.admin FROM (VALUES
    (1201, 'Harlow Cedar Ridge',
        'Project: Harlow Cedar Ridge' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Site Location:  1800 Industrial Pkwy, Baton Rouge, Louisiana, 70802' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Offsite warehouse: 220 Depot Rd, Port Allen, Louisiana, 70767',
        1000, '20260302', 0, '20260223', 'DDD03B3B-6A25-4BBA-91A4-68E94D3E14DA'),
    (1202, 'Harlow Cedar Point',
        'Project: Harlow Cedar Point' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Site Location:  915 Prairie Rd, Gonzales, Louisiana, 70737',
        1000, '20260504', 0, '20260428', 'DDD03B3B-6A25-4BBA-91A4-68E94D3E14DA'),
    (1203, 'Harlow Oak Hollow',
        'Project: Harlow Oak Hollow' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Site Location:  47 Hollow Creek Rd, Natchitoches, Louisiana, 71457' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'On hold until the utility confirms the energisation date.',
        1001, '20260615', 0, '20260609', '5D335B80-8642-4756-B9FA-17E22709DA25'),
    (1204, 'Harlow Pine Bluff',
        'Project: Harlow Pine Bluff' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Site Location:  300 Bluff Rd, Vicksburg, Mississippi, 39180' + CHAR(13) + CHAR(10) + CHAR(13) + CHAR(10) + 'Handed over and archived.',
        1002, '20250901', 1, '20250822', 'DA4D0A4B-DB52-46C1-8D5D-2AE21F5F4104')
) v(id, name, descr, status, started, archived, entered, admin)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblProjects p WHERE p.lProjectID = v.id);
SET IDENTITY_INSERT dbo.tblProjects OFF;
GO

-- ── levels: every project has Level 1 to Level 3 (as the real projects do) ──

SET IDENTITY_INSERT dbo.tblProjectLevels ON;
INSERT dbo.tblProjectLevels (lPLevelID, sLevel, lProjectID, lOrder)
SELECT 3000 + (p.id - 1201) * 3 + l.n, 'Level ' + CAST(l.n AS varchar(2)), p.id, l.n
FROM (VALUES (1201), (1202), (1203), (1204)) p(id) CROSS JOIN (VALUES (1), (2), (3)) l(n)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblProjectLevels x WHERE x.lPLevelID = 3000 + (p.id - 1201) * 3 + l.n);
SET IDENTITY_INSERT dbo.tblProjectLevels OFF;
GO

-- ── which user groups see which projects ──────────────────────────────────

INSERT dbo.tblProjectUserGroups (lProjectID, lUserGroupID)
SELECT v.project, v.grp FROM (VALUES
    (1201, 1003), (1202, 1003), (1203, 1003), (1204, 1003),   -- electrical contractor (the archived project too: it must still never be told)
    (1201, 1006), (1202, 1006), (1203, 1006),                 -- functional test group
    (1202, 1000), (1203, 1000),                               -- mechanical contractor
    (1201, 1009), (1202, 1009), (1203, 1009),                 -- QA/QC
    (1201, 1100)                                              -- the owner's admins: Cedar Ridge
) v(project, grp)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblProjectUserGroups g WHERE g.lProjectID = v.project AND g.lUserGroupID = v.grp);
GO

-- ── the tests of every project: seven per project, in three levels (as in the real data) ──

SET IDENTITY_INSERT dbo.tblProjectScripts ON;
INSERT dbo.tblProjectScripts (lProjectScriptID, lProjectID, lPLevelID, chrTitle, lOrder)
SELECT 1301 + (p.id - 1201) * 10 + s.n, p.id, 3000 + (p.id - 1201) * 3 + s.lvl, s.title, s.ord
FROM (VALUES (1201), (1202), (1203), (1204)) p(id)
CROSS JOIN (VALUES
    (0, 1, N'Site Arrival Inspection Checklist', 1),
    (1, 1, N'Factory Witness Test / Equipment Acceptance: Electrical', 2),
    (2, 1, N'Factory Witness Test / Equipment Acceptance: Mechanical', 3),
    (3, 2, N'Installation Verification (Pre-Functional Checklist): Electrical', 1),
    (4, 2, N'Installation Verification (Pre-Functional Checklist): Mechanical', 2),
    (5, 3, N'Start-Up and Component Testing: Electrical', 1),
    (6, 3, N'Start-Up and Component Testing: Mechanical', 2)
) s(n, lvl, title, ord)
WHERE NOT EXISTS (SELECT 1 FROM dbo.tblProjectScripts x WHERE x.lProjectScriptID = 1301 + (p.id - 1201) * 10 + s.n);
SET IDENTITY_INSERT dbo.tblProjectScripts OFF;
GO
