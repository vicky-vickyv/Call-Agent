-- IVR_SampleDb, phase 3b: the equipment of each project and the assets in it. Run in IVR_SampleDb after 03-seed-projects.sql (sqlcmd -d IVR_SampleDb -I). Safe to run again: it does nothing
-- when the projects already have equipment (90-reset-project-data.sql empties them first).
--
-- No random numbers: every row comes from its id, so the counts below are the same every time and the expected answers (05-... and the test card) can be written down.
-- Equipment: 104 pieces in 4 projects (48 Cedar Ridge, 34 Cedar Point, 18 Oak Hollow, 4 Pine Bluff, the archived one). Most sit in the three "powerbox" categories as in the real data;
-- the rest are spread over seven other kinds, and one kind (Dx Cracs) has nothing in it. Tags are written like the real ones: SITE-PB01.TYPE.01 (the powerbox, the kind of
-- equipment, the number). Two panelboards of Cedar Ridge share one tag, as real equipment sometimes does, so that a search by tag finds two.
-- Level reached (CurrentLevel): 20% none yet, 30% Level 1, 30% Level 2, 20% Level 3. Serial numbers on about half of them (some in the second serial column).
-- Assets: about 1,000. Most belong to a piece of equipment (3 to 10 each), the rest to the project only. About 12% have no description, 4% no category, 2% are inactive.

SET NOCOUNT ON;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.tblProjectEquipment WHERE lProjectID BETWEEN 1201 AND 1204)
BEGIN
    CREATE TABLE #bp (BpId int NOT NULL PRIMARY KEY, CategoryId int NOT NULL, Name varchar(250) NOT NULL, TypeCode varchar(10) NOT NULL, Model nvarchar(50) NOT NULL, Boxes int NOT NULL,
                      C1 int NOT NULL, C2 int NOT NULL, C3 int NOT NULL, C4 int NOT NULL);   -- C1..C4: how many in each project
    INSERT #bp VALUES
        (1,  309, 'LV Switchboard',                          'MSB',    'QED-2 4000A',                  4, 4, 3, 2, 1),
        (2,  309, 'Dry-type transformer',                    'PTX',    'EE15S3H',                      4, 6, 4, 2, 1),
        (3,  309, 'NQ Panelboard - Schneider Electric',      'PBGPL',  'NQ MB PNLB (INT BOX TRIM)',    4, 8, 6, 3, 1),
        (4,  309, 'Load center',                             'PBUPSA', 'QO612L100S',                   4, 4, 3, 2, 0),
        (5,  309, 'Power encased track busway',              'BW',     '',                             4, 3, 2, 1, 0),
        (6,  311, 'Ring Main Unit',                          'MVS',    '8DJH36-48330',                 2, 2, 2, 1, 1),
        (7,  311, 'NF Panelboard - Schneider Electric',      'PBMECH', 'NF MB PNLB (INT BOX TRIM)',    2, 3, 2, 1, 0),
        (8,  310, 'Load center',                             'PBNET',  'QO612L100S',                   2, 2, 2, 1, 0),
        (9,  310, 'Power encased track busway',              'BWN',    '',                             2, 1, 1, 0, 0),
        (10, 258, 'Automatic transfer switch',               'ATS',    'ASCO 7000 Series 800A',        2, 2, 1, 1, 0),
        (11, 263, 'Standby generator',                       'GEN',    'Cummins C2000D5',              1, 1, 1, 1, 0),
        (12, 236, 'Battery string',                          'BAT',    'Vision 6FM200X',               2, 2, 1, 0, 0),
        (13, 273, 'Battery monitoring system',               'BMS',    'BMS-2000',                     1, 1, 0, 0, 0),
        (14, 287, 'Booster pump',                            'BP',     'Grundfos CR 32-4',             2, 2, 1, 1, 0),
        (15, 296, 'Circulation pump',                        'CP',     'Bell & Gossett e-80 3x3x9',    2, 2, 1, 0, 0),
        (16, 300, 'Cooling coil fan',                        'CCF',    'Greenheck SQ-98-VG',           2, 2, 2, 1, 0),
        (17, 301, 'Condensing unit',                         'CU',     'Daikin RZQ36',                 1, 1, 1, 0, 0),
        (18, 302, 'Bypass damper',                           'BD',     'Ruskin CD50',                  1, 1, 1, 0, 0),
        (19, 304, 'Cam-Lok power panel',                     'CL',     'Powerlok 400A',                1, 1, 0, 1, 0);

    SET IDENTITY_INSERT dbo.tblProjectEquipment ON;
    ;WITH nums AS (SELECT TOP (12) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects),
    proj AS (SELECT p.id AS ProjectId, p.site AS Site, p.idx AS Idx FROM (VALUES (1201, 'HCR1', 1), (1202, 'HCP1', 2), (1203, 'HOH1', 3), (1204, 'HPB1', 4)) p(id, site, idx)),
    items AS
    (
        SELECT p.ProjectId, p.Site, p.Idx, b.BpId, b.CategoryId, b.Name, b.TypeCode, b.Model, b.Boxes, nums.n AS N
        FROM proj p CROSS JOIN #bp b
        JOIN nums ON nums.n <= CASE p.Idx WHEN 1 THEN b.C1 WHEN 2 THEN b.C2 WHEN 3 THEN b.C3 ELSE b.C4 END
    ),
    numbered AS (SELECT i.*, 4000 + ROW_NUMBER() OVER (ORDER BY i.ProjectId, i.BpId, i.N) AS Id FROM items i)
    INSERT dbo.tblProjectEquipment (lProjectEquipmentID, lProjectID, lPECategoryID, sName, sDescription, sTag, sSerialNo, sModel, sSN, CurrentLevel)
    SELECT 0 + n.Id, n.ProjectId, n.CategoryId, n.Name,
           n.Name + ' in powerbox PB' + RIGHT('0' + CAST(((n.N - 1) % n.Boxes) + 1 AS varchar(3)), 2),
           n.Site + '-PB' + RIGHT('0' + CAST(((n.N - 1) % n.Boxes) + 1 AS varchar(3)), 2) + '.' + n.TypeCode + '.' + RIGHT('0' + CAST(((n.N - 1) / n.Boxes) + 1 AS varchar(3)), 2),
           CASE WHEN n.Id % 5 < 2 THEN 'S/N ' + RIGHT('000000' + CAST((n.Id * 7919) % 1000000 AS varchar(10)), 6) END,
           n.Model,
           CASE WHEN n.Id % 5 >= 2 AND n.Id % 7 = 0 THEN N'SN' + RIGHT('000000' + CAST((n.Id * 104729) % 1000000 AS varchar(10)), 6) END,
           CASE WHEN n.Id % 10 <= 1 THEN NULL
                WHEN n.Id % 10 <= 4 THEN CAST(3000 + (n.Idx - 1) * 3 + 1 AS decimal(18, 0))
                WHEN n.Id % 10 <= 7 THEN CAST(3000 + (n.Idx - 1) * 3 + 2 AS decimal(18, 0))
                ELSE CAST(3000 + (n.Idx - 1) * 3 + 3 AS decimal(18, 0)) END
    FROM numbered n;
    SET IDENTITY_INSERT dbo.tblProjectEquipment OFF;
END
GO

-- two panelboards of Cedar Ridge that carry the same tag
IF EXISTS (SELECT 1 FROM dbo.tblProjectEquipment WHERE lProjectID = 1201 AND sTag = 'HCR1-PB01.PBGPL.01')
   AND (SELECT COUNT(*) FROM dbo.tblProjectEquipment WHERE lProjectID = 1201 AND sTag = 'HCR1-PB01.PBGPL.01') = 1
UPDATE dbo.tblProjectEquipment SET sTag = 'HCR1-PB01.PBGPL.01'
WHERE lProjectID = 1201 AND sTag = 'HCR1-PB02.PBGPL.01';
GO

-- ── assets ────────────────────────────────────────────────────────────────

IF NOT EXISTS (SELECT 1 FROM dbo.Assets WHERE ProjectID BETWEEN 1201 AND 1204)
BEGIN
    -- what an asset can be, by kind of equipment: E electrical, M mechanical, U general (belongs to the project only)
    CREATE TABLE #kind (Grp char(1) NOT NULL, Seq int NOT NULL, CatId int NOT NULL, Descr nvarchar(300) NOT NULL, PRIMARY KEY (Grp, Seq));
    INSERT #kind VALUES
        ('E', 1, 1001, N'Circuit breaker, molded case, 3P 400A'), ('E', 2, 1001, N'Surge protective device, 120kA per phase'), ('E', 3, 1001, N'Current transformer, 400:5, metering class'),
        ('E', 4, 1001, N'Power quality meter, Schneider PM8000'), ('E', 5, 1001, N'RING MAIN UNIT, GIS, 34.5kV, 1250A, 40kAIC'), ('E', 6, 1002, N'Disconnect switch, fusible, 100A 3P'),
        ('E', 7, 1002, N'Control power transformer, 480-120V 1kVA'), ('E', 8, 1002, N'Fuse block, class J 60A 3P'), ('E', 9, 1002, N'Pilot light, red LED 22mm'),
        ('E', 10, 1010, N'Ethernet switch, 24-port managed, DIN rail'), ('E', 11, 1010, N'Modbus TCP gateway'), ('E', 12, 1010, N'Temperature sensor, RTD, 3-wire'),
        ('E', 13, 1009, N'Emergency stop pushbutton station'), ('E', 14, 1009, N'Annunciator panel, 8-point'),
        ('M', 1, 1004, N'SQ-98-VG Greenheck Fans'), ('M', 2, 1004, N'Pump motor, 7.5hp 460V 1800rpm'), ('M', 3, 1004, N'Expansion tank, 30 gal, bladder type'),
        ('M', 4, 1005, N'VIC-300 MASTERSEAL BUTTERFLY VALVE W/GO'), ('M', 5, 1005, N'Pressure Gauge Radial DN15 (1/2"), Threaded male'), ('M', 6, 1005, N'Drain Cock Valve Threaded'),
        ('M', 7, 1005, N'Strainer, Y-type, flanged 4 in'), ('M', 8, 1005, N'Butterfly Valve With Series Gear Operators'), ('M', 9, 1003, N'Differential pressure transmitter, 0-50 psi'),
        ('M', 10, 1003, N'Variable frequency drive, 15hp 460V'), ('M', 11, 1000, N'Fire dampers DFD-110'), ('M', 12, 1000, N'Intake Louver ESD-435'), ('M', 13, 1000, N'Flexible duct connector, 24x24'),
        ('U', 1, 1007, N'Emergency eyewash station, wall mounted'), ('U', 2, 1007, N'Floor drain, cast iron 3 in'), ('U', 3, 1007, N'Hose bibb, 3/4 in'),
        ('U', 4, 1006, N'Elbow 90 deg, grooved 4 in'), ('U', 5, 1006, N'Reducing tee, grooved 4x2 in'), ('U', 6, 1006, N'Rigid coupling, grooved 4 in'),
        ('U', 7, 1008, N'Supply air diffuser, 24x24'), ('U', 8, 1008, N'Return air grille, 24x12'), ('U', 9, 1009, N'Strobe horn, wall mount'),
        ('U', 10, 1010, N'Door contact, surface mount'), ('U', 11, 1010, N'Card reader, proximity'), ('U', 12, 1002, N'Exit sign, LED');

    SET IDENTITY_INSERT dbo.Assets ON;
    ;WITH nums AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN (SELECT TOP (2) 1 AS x FROM sys.all_objects) b),
    sizes AS (SELECT Grp, COUNT(*) AS Cnt FROM #kind GROUP BY Grp),
    linked AS
    (
        SELECT e.lProjectID AS ProjectId, e.lProjectEquipmentID AS EquipmentId, nums.n AS K,
               CASE WHEN e.lPECategoryID IN (287, 296, 300, 301, 302) THEN 'M' ELSE 'E' END AS Grp
        FROM dbo.tblProjectEquipment e
        JOIN nums ON nums.n <= 3 + (e.lProjectEquipmentID * 7) % 8
        WHERE e.lProjectID BETWEEN 1201 AND 1204
    ),
    unlinked AS
    (
        SELECT p.id AS ProjectId, CAST(NULL AS int) AS EquipmentId, nums.n AS K, 'U' AS Grp
        FROM (VALUES (1201, 160), (1202, 110), (1203, 60), (1204, 20)) p(id, cnt) JOIN nums ON nums.n <= p.cnt
    ),
    allrows AS (SELECT * FROM linked UNION ALL SELECT * FROM unlinked),
    numbered AS (SELECT a.*, 20000 + ROW_NUMBER() OVER (ORDER BY a.ProjectId, CASE WHEN a.EquipmentId IS NULL THEN 1 ELSE 0 END, a.EquipmentId, a.K) AS Id FROM allrows a),
    picked AS
    (
        SELECT n.*, k.CatId, k.Descr
        FROM numbered n
        JOIN sizes s ON s.Grp = n.Grp
        JOIN #kind k ON k.Grp = n.Grp AND k.Seq = ((ISNULL(n.EquipmentId, n.ProjectId) * 3 + n.K * 5) % s.Cnt) + 1
    )
    INSERT dbo.Assets (AssetID, Description, IsActive, AssetCategoryID, ProjectID, lProjectEquipmentID)
    SELECT p.Id,
           CASE WHEN (p.Id * 37) % 100 < 12 THEN CASE WHEN p.Id % 2 = 0 THEN N'' ELSE NULL END ELSE p.Descr END,
           CASE WHEN p.Id % 50 = 0 THEN 0 ELSE 1 END,
           CASE WHEN (p.Id * 53) % 100 < 4 THEN NULL ELSE p.CatId END,
           p.ProjectId, p.EquipmentId
    FROM picked p;
    SET IDENTITY_INSERT dbo.Assets OFF;
END
GO
