@echo off
setlocal
cd /d "%~dp0"

echo ============================================================
echo   1. Building and Publishing Standalone Executable...
echo ============================================================
call "%~dp0build_and_publish.bat"
if %ERRORLEVEL% neq 0 (
    echo.
    echo ============================================================
    echo   [ERROR] Build step failed with code %ERRORLEVEL%!
    echo ============================================================
    pause
    exit /b %ERRORLEVEL%
)

echo.
echo ============================================================
echo   2. Creating Portable ZIP Archive...
echo ============================================================
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0create_portable_zip.ps1"

echo.
echo ============================================================
echo   3. Checking for Inno Setup Compiler (Setup.exe)...
echo ============================================================
set "ISCC_PATH="
if exist "%ProgramFiles%\Inno Setup 7\ISCC.exe" set "ISCC_PATH=%ProgramFiles%\Inno Setup 7\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 7\ISCC.exe" set "ISCC_PATH=%ProgramFiles(x86)%\Inno Setup 7\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC_PATH=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC_PATH=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if exist "%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe" set "ISCC_PATH=%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe"
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC_PATH=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"

if defined ISCC_PATH (
    echo Found Inno Setup at: %ISCC_PATH%
    echo Compiling Setup.exe installer...
    "%ISCC_PATH%" "%~dp0installer\ZanburakSetup.iss"
    echo Setup installer created successfully!
) else (
    echo Inno Setup compiler was not found.
    echo Please make sure Inno Setup is installed, or compile installer\ZanburakSetup.iss directly.
)

echo.
echo ============================================================
echo   Packages ready in: %~dp0dist
echo ============================================================
dir "%~dp0dist"
pause
