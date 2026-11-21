@echo off
setlocal
cd /d "%~dp0"

echo [1/3] Terminating running instances...
powershell -NoProfile -Command "Stop-Process -Name 'ZanburakVideoProcessor' -Force -ErrorAction SilentlyContinue" >nul 2>&1

echo [2/3] Publishing self-contained win-x64 build...
set APPDATA=%~dp0.dotnet_home
set USERPROFILE=%~dp0.dotnet_home
set DOTNET_CLI_HOME=%~dp0.dotnet_home
set NUGET_PACKAGES=%~dp0.nuget

"%~dp0.dotnet\dotnet.exe" publish "%~dp0src\ZanburakVideoProcessor\ZanburakVideoProcessor.csproj" -c Release -r win-x64 --self-contained true --configfile "%~dp0NuGet.Config" -o "%~dp0publish_latest"
if %ERRORLEVEL% neq 0 (
    echo.
    echo ============================================================
    echo   [ERROR] dotnet publish failed with code %ERRORLEVEL%!
    echo ============================================================
    pause
    exit /b %ERRORLEVEL%
)

echo [3/3] Syncing to publish folder...
robocopy "%~dp0src\ZanburakVideoProcessor\Assets" "%~dp0publish_latest\Assets" /E /R:1 /W:1 >nul 2>&1
robocopy "%~dp0publish_latest" "%~dp0publish" /MIR /R:1 /W:1 >nul 2>&1

rem Robocopy exit codes: 0-7 mean success (files copied / up to date). Reset errorlevel to 0.
if %ERRORLEVEL% leq 7 (
    set ERRORLEVEL=0
) else (
    echo [ERROR] Robocopy failed with code %ERRORLEVEL%!
    pause
    exit /b %ERRORLEVEL%
)

echo Done! Standalone self-contained build published successfully.
exit /b 0
