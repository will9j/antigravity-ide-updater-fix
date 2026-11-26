@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
set "EXE=%SCRIPT_DIR%dist\antigravity-ide-updater-fix.exe"
if not exist "%EXE%" (
    echo [ERROR] Executable not found: %EXE%
    echo Run from the repository root first: powershell -ExecutionPolicy Bypass -File build.ps1
    pause
    exit /b 1
)
"%EXE%" %*
