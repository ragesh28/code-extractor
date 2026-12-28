@echo off
setlocal
set "OUT=%~dp0final-round-desktop-3.0.8-setup.exe"
set "EXPECTED_SHA=60f3d4c1f5f8740c5751e5987ec74293b8a8df99f8450057f5422daa8ef27879"

if not exist "%~dp0part1.bin" (echo Missing part1.bin& pause& exit /b 1)
if not exist "%~dp0part2.bin" (echo Missing part2.bin& pause& exit /b 1)
if not exist "%~dp0part3.bin" (echo Missing part3.bin& pause& exit /b 1)
if not exist "%~dp0part4.bin" (echo Missing part4.bin& pause& exit /b 1)

echo Combining parts into final-round-desktop-3.0.8-setup.exe...
copy /b "%~dp0part1.bin"+"%~dp0part2.bin"+"%~dp0part3.bin"+"%~dp0part4.bin" "%OUT%" >nul
if errorlevel 1 (
    echo Failed to combine parts.
    pause
    exit /b 1
)

echo Verifying SHA-256 checksum...
powershell -NoProfile -Command "if ((Get-FileHash -LiteralPath $env:OUT -Algorithm SHA256).Hash.ToLowerInvariant() -ne $env:EXPECTED_SHA) { exit 1 }"
if errorlevel 1 (
    echo ERROR: SHA-256 mismatch! Combined file may be corrupted or incomplete.
    pause
    exit /b 1
)

echo.
echo Success! Rebuilt: %OUT%
echo SHA-256 verified: %EXPECTED_SHA%
pause
