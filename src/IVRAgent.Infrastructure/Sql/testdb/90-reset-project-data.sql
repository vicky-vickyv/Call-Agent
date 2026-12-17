-- IVR_SampleDb: removes everything the seed scripts 03 to 05 made (the four projects 1201 to 1204 and what hangs on them), so they can be run again from a clean start. The reference
-- lists, the groups, the users and their profiles (02) are left. Run in IVR_SampleDb (sqlcmd -d IVR_SampleDb -I). Only for this test database: it deletes rows.
--   then run 03-seed-projects.sql, 04-seed-equipment-assets.sql, 05-seed-tests-and-issues.sql again: the same rows come back, with the same ids.

SET NOCOUNT ON;
GO

DELETE t FROM dbo.tblAssetTestData t JOIN dbo.Assets a ON a.AssetID = t.AssetID WHERE a.ProjectID BETWEEN 1201 AND 1204;
DELETE td FROM dbo.tblTestData td JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = td.lPEquipmentID WHERE e.lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblDeficiency WHERE lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.Assets WHERE ProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblProjectEquipment WHERE lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblProjectScripts WHERE lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblProjectLevels WHERE lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblProjectUserGroups WHERE lProjectID BETWEEN 1201 AND 1204;
DELETE FROM dbo.tblProjects WHERE lProjectID BETWEEN 1201 AND 1204;
GO
