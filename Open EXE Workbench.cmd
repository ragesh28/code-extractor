@echo off
setlocal
set "WORKBENCH_EXE=%~dp0artifacts\ExeWorkbench-v2.3.2-win-x64\ExeWorkbench.exe"

if not exist "%WORKBENCH_EXE%" (
    echo EXE Workbench.exe was not found in artifacts\ExeWorkbench-v2.3.2-win-x64.
    echo See README.md for the build command.
    pause
    exit /b 1
)

start "" "%WORKBENCH_EXE%"
