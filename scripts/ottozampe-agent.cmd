@echo off
rem Launcher for AI agents: always runs OttoZampe in agent mode (read-only commands only).
rem Allowed: --schema, --summary, --evidence, --query, --help.
rem Build the program first (and rebuild after any code changes):
rem   dotnet publish src/OttoZampe -c Release -o dist
rem Exit codes: 0 = ok, 1 = error, 2 = blocked by agent mode, 3 = dist\OttoZampe.dll missing.
rem Caveat: cmd.exe expands %name% inside arguments before passing them to OttoZampe.
rem   Avoid % in arguments (in --query, use instr(col, 'x') > 0 instead of LIKE '%x%').
setlocal
for %%I in ("%~dp0..") do set "OTTOZAMPE_HOME=%%~fI"
if not exist "%OTTOZAMPE_HOME%\dist\OttoZampe.dll" (
    echo Error: "%OTTOZAMPE_HOME%\dist\OttoZampe.dll" not found. Build it first with: dotnet publish src/OttoZampe -c Release -o dist 1>&2
    exit /b 3
)
set "OTTOZAMPE_AGENT=1"
dotnet "%OTTOZAMPE_HOME%\dist\OttoZampe.dll" --agent %*
exit /b %ERRORLEVEL%
