-- IVR_SampleDb, phase 3c: the test results of the equipment and the assets, and the issues raised in the projects. Run in IVR_SampleDb after 04-seed-equipment-assets.sql
-- (sqlcmd -d IVR_SampleDb -I). Safe to run again: it does nothing for a part that is already there (90-reset-project-data.sql empties them first).
--
-- Tests of a piece of equipment follow how far it has come: a piece that has reached Level 2 has its Level 1 tests signed and its Level 2 tests under way (about a third signed);
-- a piece with no level yet has no tests. Site arrival applies to everything; the electrical tests to electrical equipment, the mechanical ones to pumps, fans, units and dampers.
-- A quarter of the assets have their two Level 1 tests, about two thirds of them signed. Dates are fixed in the weeks before 10 November 2026; a test is signed one to three days
-- after it was done (equipment tests never later than 10 November, asset tests never later than 11 November).

SET NOCOUNT ON;
GO

-- ── tests of equipment ────────────────────────────────────────────────────

IF NOT EXISTS (SELECT 1 FROM dbo.tblTestData td JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = td.lPEquipmentID WHERE e.lProjectID BETWEEN 1201 AND 1204)
BEGIN
    SET IDENTITY_INSERT dbo.tblTestData ON;
    ;WITH scripts AS
    (
        SELECT s.lProjectScriptID AS ScriptId, s.lProjectID AS ProjectId, s.lOrder AS Ord, l.lOrder AS LevelOrder,
               CASE WHEN s.chrTitle LIKE N'%Mechanical' THEN 'M' WHEN s.chrTitle LIKE N'%Electrical' THEN 'E' ELSE 'A' END AS Disc
        FROM dbo.tblProjectScripts s JOIN dbo.tblProjectLevels l ON l.lPLevelID = s.lPLevelID
        WHERE s.lProjectID BETWEEN 1201 AND 1204
    ),
    equipment AS
    (
        SELECT e.lProjectEquipmentID AS EquipmentId, e.lProjectID AS ProjectId, l.lOrder AS Reached,
               CASE WHEN e.lPECategoryID IN (287, 296, 300, 301, 302) THEN 'M' ELSE 'E' END AS Disc
        FROM dbo.tblProjectEquipment e JOIN dbo.tblProjectLevels l ON l.lPLevelID = e.CurrentLevel
        WHERE e.lProjectID BETWEEN 1201 AND 1204
    ),
    pairs AS
    (
        SELECT e.EquipmentId, s.ScriptId, s.LevelOrder, e.Reached, s.Ord,
               CASE WHEN s.LevelOrder < e.Reached OR (s.LevelOrder = e.Reached AND (e.EquipmentId + s.Ord) % 3 = 0) THEN 1 ELSE 0 END AS Signed,
               DATEADD(day, -((e.EquipmentId * 7 + s.ScriptId) % 150), CAST('20261109' AS datetime)) AS Done
        FROM equipment e JOIN scripts s ON s.ProjectId = e.ProjectId AND s.LevelOrder <= e.Reached AND (s.Disc = 'A' OR s.Disc = e.Disc)
    ),
    numbered AS (SELECT p.*, 9000 + ROW_NUMBER() OVER (ORDER BY p.EquipmentId, p.ScriptId) AS Id FROM pairs p)
    INSERT dbo.tblTestData (lTestDataID, lProjectScriptID, lPEquipmentID, datTestDate, dSigned)
    SELECT n.Id, n.ScriptId, n.EquipmentId, n.Done,
           CASE WHEN n.Signed = 0 THEN NULL
                WHEN DATEADD(day, 1 + (n.EquipmentId + n.ScriptId) % 3, n.Done) > CAST('20261110' AS datetime) THEN CAST('20261110' AS datetime)
                ELSE DATEADD(day, 1 + (n.EquipmentId + n.ScriptId) % 3, n.Done) END
    FROM numbered n;
    SET IDENTITY_INSERT dbo.tblTestData OFF;
END
GO

-- ── tests of assets ───────────────────────────────────────────────────────

IF NOT EXISTS (SELECT 1 FROM dbo.tblAssetTestData t JOIN dbo.Assets a ON a.AssetID = t.AssetID WHERE a.ProjectID BETWEEN 1201 AND 1204)
BEGIN
    SET IDENTITY_INSERT dbo.tblAssetTestData ON;
    ;WITH scripts AS
    (
        SELECT s.lProjectScriptID AS ScriptId, s.lProjectID AS ProjectId, s.lOrder AS Ord,
               CASE WHEN s.chrTitle LIKE N'%Mechanical' THEN 'M' WHEN s.chrTitle LIKE N'%Electrical' THEN 'E' ELSE 'A' END AS Disc
        FROM dbo.tblProjectScripts s JOIN dbo.tblProjectLevels l ON l.lPLevelID = s.lPLevelID
        WHERE s.lProjectID BETWEEN 1201 AND 1204 AND l.lOrder = 1
    ),
    assets AS
    (
        SELECT a.AssetID AS AssetId, a.ProjectID AS ProjectId,
               CASE WHEN a.AssetCategoryID IN (1000, 1003, 1004, 1005, 1006, 1007, 1008) THEN 'M' ELSE 'E' END AS Disc
        FROM dbo.Assets a WHERE a.ProjectID BETWEEN 1201 AND 1204 AND a.IsActive = 1 AND a.AssetID % 4 = 0
    ),
    pairs AS
    (
        SELECT a.AssetId, s.ScriptId, DATEADD(day, -((a.AssetId * 11 + s.ScriptId) % 140), CAST('20261108' AS datetime)) AS Done, CASE WHEN a.AssetId % 3 <> 0 THEN 1 ELSE 0 END AS Signed
        FROM assets a JOIN scripts s ON s.ProjectId = a.ProjectId AND (s.Disc = 'A' OR s.Disc = a.Disc)
    ),
    numbered AS (SELECT p.*, 30000 + ROW_NUMBER() OVER (ORDER BY p.AssetId, p.ScriptId) AS Id FROM pairs p)
    INSERT dbo.tblAssetTestData (lAssetTestDataID, lProjectScriptID, AssetID, datTestDate, dSigned)
    SELECT n.Id, n.ScriptId, n.AssetId, n.Done, CASE WHEN n.Signed = 1 THEN DATEADD(day, 1 + n.AssetId % 3, n.Done) END FROM numbered n;
    SET IDENTITY_INSERT dbo.tblAssetTestData OFF;
END
GO

-- ── issues raised in the projects ─────────────────────────────────────────
-- status: 1000 Open, 1002 Pending Verification, 1001 Closed. A note may be empty, an issue may have no kind, and the archived project (Pine Bluff) has one that must never be told.

IF NOT EXISTS (SELECT 1 FROM dbo.tblDeficiency WHERE lProjectID BETWEEN 1201 AND 1204)
BEGIN
    SET IDENTITY_INSERT dbo.tblDeficiency ON;
    INSERT dbo.tblDeficiency (lDeficiencyID, lProjectID, lCategoryID, DeficiencyDescription, DeficiencyStatusID, datIssueInitiated, Notes)
    SELECT v.id, v.project, v.category, v.descr, v.status, v.raised, v.note FROM (VALUES
        -- Cedar Ridge
        (501, 1201, 1004, 'Breaker 52-4A racks in but will not close; closing spring does not charge',               1000, '20261028 09:40:00', N'Vendor service engineer to attend; spare spring motor ordered.'),
        (502, 1201, 1016, 'Nameplate on dry-type transformer PTX does not match the approved submittal',            1002, '20261014 14:05:00', N'Corrected nameplate installed. Awaiting QA/QC check.'),
        (503, 1201, 1025, 'Torque markings missing on busway bolted joints in powerbox 02',                         1001, '20260930 11:20:00', N'Re-torqued and marked, witnessed on 2 October.'),
        (504, 1201, 1027, 'CT secondary polarity reversed on the metering circuit of the main switchboard',         1000, '20261103 16:15:00', N'Reverse the leads at the CT shorting block, then repeat the ratio and polarity test.'),
        (505, 1201, 1037, 'EPMS shows no communication from the UPS output panel',                                  1000, '20261106 08:30:00', CAST(NULL AS nvarchar(max))),
        (506, 1201, 1011, 'Final cleaning required in the switchgear room before energisation',                     1001, '20261009 13:00:00', CAST(NULL AS nvarchar(max))),
        -- Cedar Point
        (507, 1202, 1032, 'Cooling coil fan runs backwards at start-up; rotation reversed',                         1000, '20261107 10:10:00', N'Swap two phases at the starter and recheck the amps.'),
        (508, 1202, 1022, 'Acceptance stickers missing on the automatic transfer switch',                           1002, '20261020 15:45:00', N'Stickers fitted; QA/QC to verify on the next walk-down.'),
        (509, 1202, 1014, 'Grounding conductor not terminated at the generator neutral bar',                        1000, '20261022 12:25:00', N'Contractor to terminate. Photo evidence required before closing.'),
        (510, 1202, 1036, 'Display fault on the battery monitoring unit',                                           1001, '20261002 09:00:00', N'Unit replaced under warranty.'),
        -- Oak Hollow (on hold)
        (511, 1203, 1035, 'Debris and packaging left in the mechanical room',                                       1001, '20260911 14:30:00', CAST(NULL AS nvarchar(max))),
        (512, 1203, 1024, 'VFD settings missing for the circulation pump drive',                                    1000, '20260918 10:50:00', N'Settings sheet requested from the pump supplier.'),
        (513, 1203, 1033, 'Sequence of operations not loaded in the controller',                                    1000, '20260920 16:05:00', N'On hold with the project.'),
        (514, 1203, NULL, 'General observation recorded during the walk-down: access to the east powerbox is blocked', 1000, '20260925 08:15:00', CAST(NULL AS nvarchar(max))),
        -- Pine Bluff (archived): never told to a caller
        (515, 1204, 1040, 'Faulty battery cell reading low voltage',                                                1001, '20260315 10:00:00', N'Cell replaced and string re-tested.')
    ) v(id, project, category, descr, status, raised, note);
    SET IDENTITY_INSERT dbo.tblDeficiency OFF;
END
GO
