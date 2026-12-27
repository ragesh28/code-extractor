[CmdletBinding()]
param([string[]] $AdditionalInstallers = @())

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$scratchRoot = Join-Path $projectRoot 'artifacts/smoke'
$fixturePath = Join-Path $scratchRoot 'fixture'
$bundlePath = Join-Path $scratchRoot 'bundle'

function Invoke-Checked([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet exited with code $LASTEXITCODE." }
}

Invoke-Checked @('build', "$projectRoot/tests/Fixture/Fixture.csproj", '-o', $fixturePath)
Invoke-Checked @('publish', "$projectRoot/tests/Fixture/Fixture.csproj", '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', '-o', $bundlePath)
Invoke-Checked (@('run', '--project', "$projectRoot/tests/Smoke/Smoke.csproj", '--', $fixturePath,
    (Join-Path $bundlePath 'RecoveryFixture.exe')) + $AdditionalInstallers)
