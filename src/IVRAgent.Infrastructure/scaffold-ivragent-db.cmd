@echo off
REM Run from CMD, passing your connection string:
REM   scaffold-ivragent-db.cmd -ConnectionString "Server=.\SQLEXPRESS;Database=Call Agent;Trusted_Connection=True;TrustServerCertificate=True;"

cd /d "%~dp0\..\.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scaffold-ivragent-db.ps1" %*
if errorlevel 1 pause
exit /b %ERRORLEVEL%
