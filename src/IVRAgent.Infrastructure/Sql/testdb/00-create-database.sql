-- The test database for the call agent: IVR_SampleDb. Run this first, connected to "master". Safe to run again.
--
-- It is a small stand-in for a real projects database, which the call agent only READS (ConnectionStrings:Projects). It has the same table and column names for the
-- 17 tables the flows read, so a flow written for one runs on the other and moving to the real database is a change of connection string. Everything in it is invented.
-- The call agent never writes to it. Order: 00-create-database.sql (master), 01-schema.sql, then the seed scripts (all in IVR_SampleDb).

IF DB_ID(N'IVR_SampleDb') IS NULL
    CREATE DATABASE [IVR_SampleDb];
GO
