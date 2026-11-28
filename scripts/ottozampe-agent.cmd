@echo off
rem Launcher for AI agents: always runs OttoZampe in agent mode (read-only commands only).
rem Allowed: --schema, --summary, --evidence, --query, --help.
rem Build the program first:  dotnet publish src/OttoZampe -c Release -o dist
setlocal
for %%I in ("%~dp0..") do set "OTTOZAMPE_HOME=%%~fI"
set "OTTOZAMPE_AGENT=1"
dotnet "%OTTOZAMPE_HOME%\dist\OttoZampe.dll" --agent %*
exit /b %ERRORLEVEL%
