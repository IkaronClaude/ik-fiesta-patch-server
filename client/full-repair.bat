@echo off
setlocal
:: ================================================================
:: Fiesta Client Full Repair  --  re-downloads the ENTIRE client from the
:: server's /download, then patches it up to date. Last resort (large) for a
:: client too broken for the light repair.bat. Reads patcher.config like patch.bat.
:: ================================================================
set "FIESTA_SELF=%~f0"
set "FIESTA_CLIENT=%~dp0"
if "%FIESTA_CLIENT:~-1%"=="\" set "FIESTA_CLIENT=%FIESTA_CLIENT:~0,-1%"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "$s=[IO.File]::ReadAllText($env:FIESTA_SELF);" ^
    "$p=$s.Substring($s.LastIndexOf('<#')+2);" ^
    "$p=$p.Substring(0,$p.IndexOf('#>'));" ^
    "Invoke-Expression $p"
if %errorlevel% neq 0 (
    echo.
    echo Full repair failed. See the error above.
    pause
    exit /b 1
)
echo.
echo Full client downloaded. Patching up to date...
call "%~dp0patch.bat"
exit /b

<#
$ErrorActionPreference = 'Stop'
$configPath = Join-Path (Split-Path -Parent $env:FIESTA_SELF) 'patcher.config'
if (-not (Test-Path $configPath)) {
    Write-Host "ERROR: patcher.config not found at $configPath" -ForegroundColor Red; exit 1
}
$patchUrl = $null
foreach ($line in Get-Content $configPath) {
    if ($line -match '^PatchUrl=(.+)$') { $patchUrl = $Matches[1].Trim() }
}
if (-not $patchUrl) {
    Write-Host "ERROR: PatchUrl not set in patcher.config" -ForegroundColor Red; exit 1
}
$patchUrl = $patchUrl.TrimEnd('/') + '/'
$clientDir = $env:FIESTA_CLIENT

Write-Host 'Fiesta Full Repair'
Write-Host "  Server: $patchUrl"
Write-Host "  Folder: $clientDir"
Write-Host ''
Write-Host 'Downloading the full client (this can be large)...'
if (-not (Test-Path $clientDir)) { New-Item -ItemType Directory $clientDir -Force | Out-Null }
$tmp = Join-Path $env:TEMP 'fiesta-full-client.zip'
try   { Invoke-WebRequest -Uri "${patchUrl}download" -OutFile $tmp -UseBasicParsing }
catch { Write-Host "ERROR: Download failed: $_" -ForegroundColor Red; exit 1 }
Write-Host 'Extracting...'
Expand-Archive $tmp $clientDir -Force
Remove-Item $tmp -Force
# Reset the version so the follow-up patch.bat re-syncs from this baseline.
Set-Content (Join-Path $clientDir '.fiesta-version') 0
#>
