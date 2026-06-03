@echo off
:: ================================================================
:: Fiesta Client Repair (light)  --  re-applies the latest patches over your
:: client to fix a half-applied or corrupted update. Cheap: only the changed
:: files (the master), not the whole client.
:: For a complete re-download (rare), use full-repair.bat instead.
:: Requires patch.bat in the same folder.
:: ================================================================
if not exist "%~dp0patch.bat" (
    echo ERROR: patch.bat not found in this folder.
    pause
    exit /b 1
)

:: Version -1 makes patch.bat re-apply the master (the cumulative changed files)
:: over the current client, regardless of its recorded version.
set "VERSION_FILE=%~dp0.fiesta-version"
echo -1 > "%VERSION_FILE%"
echo Light repair: re-applying the latest patches...
echo.
call "%~dp0patch.bat"
