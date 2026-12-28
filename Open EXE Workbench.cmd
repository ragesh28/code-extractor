@echo off
setlocal
set "APP_DIR=%~dp0artifacts\ExeWorkbench-v2.8-win-x64"
set "WORKBENCH_EXE=%APP_DIR%\ExeWorkbench.exe"

set "NEEDS_BUILD=0"
if not exist "%WORKBENCH_EXE%" set "NEEDS_BUILD=1"
if "%NEEDS_BUILD%"=="0" (
    for %%F in ("%WORKBENCH_EXE%") do if %%~zF LSS 1024 set "NEEDS_BUILD=1"
)

if "%NEEDS_BUILD%"=="1" (
    where dotnet >nul 2>&1
    if errorlevel 1 (
        echo ExeWorkbench.exe has not been built yet, and the .NET SDK was not found.
        echo Install the .NET 10 SDK from https://dotnet.microsoft.com/download and re-run this script,
        echo or run the build command in README.md.
        pause
        exit /b 1
    )
    echo Building EXE Workbench for Windows x64 ^(first run only^)...
    dotnet publish "%~dp0src\ExeWorkbench\ExeWorkbench.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=embedded -o "%APP_DIR%"
    if errorlevel 1 (
        echo.
        echo Build failed. Make sure the .NET 10 SDK is installed ^(dotnet --version^).
        pause
        exit /b 1
    )
)

start "" "%WORKBENCH_EXE%"
