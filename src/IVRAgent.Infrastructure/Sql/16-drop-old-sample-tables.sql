-- Removes the OLD SAMPLE tables of the first version (2026-10, scripts 01, 02 and 04, deleted on 2026-11-17): invented companies, their people, passcodes,
-- projects, equipment, assets, tests and issues. Nothing reads them any more: the projects come from the client's own database (ConnectionStrings:Projects),
-- the quotes from ConnectionStrings:Sales, and who may call is dbo.CallerAccess (08 and 15).
-- Run in the Call Agent database (local "Call Agent", dev server "CallAgent"). BACK UP THE DATABASE FIRST. Safe to run again: what is not there is skipped.
-- Kept: AgentRequest (03), and every table of 05 to 15. (dbo.KnowledgeFact of 03 is no longer used by the application: drop it when you clean up.)

IF OBJECT_ID(N'dbo.CallerNumber', N'V') IS NOT NULL DROP VIEW dbo.CallerNumber;   -- the only object that read Company and CompanyUser
GO

-- children first, then the tables they point at
IF OBJECT_ID(N'dbo.EquipmentTest', N'U') IS NOT NULL DROP TABLE dbo.EquipmentTest;
IF OBJECT_ID(N'dbo.Asset', N'U') IS NOT NULL DROP TABLE dbo.Asset;
IF OBJECT_ID(N'dbo.Issue', N'U') IS NOT NULL DROP TABLE dbo.Issue;
IF OBJECT_ID(N'dbo.Equipment', N'U') IS NOT NULL DROP TABLE dbo.Equipment;
IF OBJECT_ID(N'dbo.Project', N'U') IS NOT NULL DROP TABLE dbo.Project;
IF OBJECT_ID(N'dbo.CompanyAccessCode', N'U') IS NOT NULL DROP TABLE dbo.CompanyAccessCode;
IF OBJECT_ID(N'dbo.CompanyUser', N'U') IS NOT NULL DROP TABLE dbo.CompanyUser;
IF OBJECT_ID(N'dbo.Company', N'U') IS NOT NULL DROP TABLE dbo.Company;
GO

-- what is left of them (must return no row)
SELECT name, type_desc FROM sys.objects
WHERE name IN (N'Company', N'CompanyUser', N'CompanyAccessCode', N'CallerNumber', N'Project', N'Equipment', N'Asset', N'EquipmentTest', N'Issue') AND schema_id = SCHEMA_ID(N'dbo');
