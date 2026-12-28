[CmdletBinding()]
param([ValidateSet('REA', 'DiE', 'Inno', 'ScanCode', 'Electron', 'PE', 'Ghidra', 'Rizin', 'Pycdc', 'GoReSym', 'Jadx', 'Webcrack', 'All')][string[]] $Engine = @('REA', 'DiE', 'Inno', 'ScanCode', 'Electron', 'PE', 'Ghidra'))

$ErrorActionPreference = 'Stop'
$engineRoot = Join-Path $env:LOCALAPPDATA 'ExeWorkbench/Tools'
New-Item -ItemType Directory -Path $engineRoot -Force | Out-Null

if ($Engine -contains 'All') {
    $Engine = @('REA', 'DiE', 'Inno', 'ScanCode', 'Electron', 'PE', 'Ghidra', 'Rizin', 'Pycdc', 'GoReSym', 'Jadx', 'Webcrack')
}

function Get-EngineArchive([string] $Uri, [string] $Folder, [string] $Sha256) {
    $download = Join-Path $engineRoot ([guid]::NewGuid().ToString() + '.zip')
    try {
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $download
        if ($Sha256 -and (Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $Sha256) {
            throw 'The downloaded archive does not match its published SHA-256.'
        }
        $sevenZip = Join-Path $env:ProgramFiles '7-Zip/7z.exe'
        $destination = Join-Path $engineRoot $Folder
        if (Test-Path -LiteralPath $sevenZip) {
            & $sevenZip x -y -bso0 -bsp0 "-o$destination" -- $download
            if ($LASTEXITCODE -ne 0) { throw 'The engine archive could not be extracted.' }
        } else {
            Expand-Archive -LiteralPath $download -DestinationPath $destination -Force
        }
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
    }
}

function Install-ReleaseAsset([string] $Repo, [string] $Tag, [string] $Name, [string] $Folder, [string] $ExpectedSha256 = '') {
    $endpoint = if ($Tag -eq 'latest') {
        "https://api.github.com/repos/$Repo/releases/latest"
    } else {
        "https://api.github.com/repos/$Repo/releases/tags/$Tag"
    }
    $release = Invoke-RestMethod $endpoint -Headers @{ 'User-Agent' = 'ExeWorkbench/2.8' }
    $asset = $release.assets | Where-Object { $_.name -like $Name } | Select-Object -First 1
    if (!$asset) { throw "Release asset matching '$Name' is missing in $Repo ($Tag)." }
    $sha = if ($ExpectedSha256) { $ExpectedSha256 } elseif ($asset.digest -like 'sha256:*') { $asset.digest.Substring(7) } else { '' }
    Get-EngineArchive $asset.browser_download_url $Folder $sha
}

foreach ($item in $Engine) {
    Write-Host "Installing $item locally"
    switch ($item) {
        'REA' {
            $nodeVersion = '24.22.1'
            $nodeArchive = "node-v$nodeVersion-win-x64.zip"
            $nodeFolder = "node-v$nodeVersion-win-x64"
            $nodeExe = Join-Path $engineRoot "node/$nodeFolder/node.exe"
            if (!(Test-Path -LiteralPath $nodeExe)) {
                $nodeBase = "https://nodejs.org/dist/v$nodeVersion"
                $hashLine = ((Invoke-WebRequest -UseBasicParsing "$nodeBase/SHASUMS256.txt").Content -split "`n") | Where-Object { $_.TrimEnd().EndsWith(" $nodeArchive") }
                if (!$hashLine) { throw 'Node.js did not publish a checksum for this archive.' }
                Get-EngineArchive "$nodeBase/$nodeArchive" 'node' ($hashLine -split '\s+')[0]
            }
            $npmCli = Join-Path (Split-Path $nodeExe) 'node_modules/npm/bin/npm-cli.js'
            & $nodeExe $npmCli install --prefix (Join-Path $engineRoot 'rea') --omit=dev --no-fund --no-audit --ignore-scripts rea-agents@6.8.0
            if ($LASTEXITCODE -ne 0) { throw 'REA installation failed.' }
            & $nodeExe (Join-Path $engineRoot 'rea/node_modules/rea-agents/scripts/rea.mjs') --version
            if ($LASTEXITCODE -ne 0) { throw 'REA installation did not pass its command-line check.' }
        }
        'DiE' {
            Install-ReleaseAsset 'horsicq/DIE-engine' '4.0.0' 'die_win64_4.0.0.zip' 'die'
        }
        'Inno' {
            Install-ReleaseAsset 'dscharrer/innoextract' '1.9' 'innoextract-1.9-windows.zip' 'inno'
            Install-ReleaseAsset 'jrathlev/InnoUnpacker-Windows-GUI' 'ui_2_2_14' 'innounp-2.zip' 'innounp'
        }
        'Electron' {
            $nodeExe = Join-Path $engineRoot 'node/node-v24.22.1-win-x64/node.exe'
            $npmCli = Join-Path (Split-Path $nodeExe) 'node_modules/npm/bin/npm-cli.js'
            & $nodeExe $npmCli install --prefix (Join-Path $engineRoot 'electron') --no-fund --no-audit --ignore-scripts '@electron/asar@4.3.4' prettier@3.10.3
            if ($LASTEXITCODE -ne 0) { throw 'Electron ASAR and Prettier installation failed.' }
        }
        'PE' {
            $analysisPython = Join-Path $engineRoot 'python/Scripts/python.exe'
            if (!(Test-Path -LiteralPath $analysisPython)) {
                & python.exe -m venv (Join-Path $engineRoot 'python')
                if ($LASTEXITCODE -ne 0) { throw 'Could not create the analysis Python environment.' }
            }
            & $analysisPython -m pip --disable-pip-version-check install pefile==2024.8.26
            if ($LASTEXITCODE -ne 0) { throw 'pefile installation failed.' }
            $ProgressPreference = 'SilentlyContinue'
            Invoke-WebRequest -UseBasicParsing 'https://raw.githubusercontent.com/extremecoders-re/pyinstxtractor/2026.07/pyinstxtractor.py' -OutFile (Join-Path $engineRoot 'python/pyinstxtractor.py')
        }
        'Ghidra' {
            Install-ReleaseAsset 'adoptium/temurin25-binaries' 'jdk-25.0.5.1+2' 'OpenJDK25U-jdk_x64_windows_hotspot_25.0.5.1_2.zip' 'java'
            Install-ReleaseAsset 'NationalSecurityAgency/ghidra' 'Ghidra_12.2_build' 'ghidra_12.2_PUBLIC_20261016.zip' 'ghidra'
        }
        'Rizin' {
            Install-ReleaseAsset 'rizinorg/rizin' 'v0.9.1' 'rizin-windows-shared64-v0.9.1.zip' 'rizin' '45ffa004e26653eaee8d262b8e6eeae09402a7d319c1f20a2ba794bd6af1cc28'
        }
        'Pycdc' {
            $pycdcDir = Join-Path $engineRoot 'pycdc'
            New-Item -ItemType Directory -Path $pycdcDir -Force | Out-Null
            $pycdcOut = Join-Path $pycdcDir 'pycdc.exe'
            $expectedSha = 'ee605ef363067e07221e03e15f40c7bff6e1877b10fa552040b5d8c86ce77801'
            $ProgressPreference = 'SilentlyContinue'
            Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/extremecoders-re/decompyle-builds/releases/download/build-28-May-2026-b428976/pycdc.exe' -OutFile $pycdcOut
            if ((Get-FileHash -LiteralPath $pycdcOut -Algorithm SHA256).Hash -ne $expectedSha) {
                Remove-Item -LiteralPath $pycdcOut -ErrorAction SilentlyContinue
                throw 'pycdc.exe did not match its published SHA-256.'
            }
        }
        'GoReSym' {
            Install-ReleaseAsset 'mandiant/GoReSym' 'v3.4.1' 'GoReSym-windows.zip' 'goresym' 'c051f182412197d834bd3cbd91424831b7aadb85dfe6548603873672560a8dea'
        }
        'Jadx' {
            Install-ReleaseAsset 'skylot/jadx' 'v1.5.7' 'jadx-1.5.7.zip' 'jadx' '1755e4242ade71a077438723689f404079592ec7764a3a0572f98fef94ebcbf3'
        }
        'Webcrack' {
            $nodeExe = Join-Path $engineRoot 'node/node-v24.22.1-win-x64/node.exe'
            if (!(Test-Path -LiteralPath $nodeExe)) { throw 'Install Electron or REA first to provide Node.js.' }
            $npmCli = Join-Path (Split-Path $nodeExe) 'node_modules/npm/bin/npm-cli.js'
            & $nodeExe $npmCli install --prefix (Join-Path $engineRoot 'webcrack') --omit=dev --no-fund --no-audit --ignore-scripts webcrack@2.16.0
            if ($LASTEXITCODE -ne 0) { throw 'webcrack installation failed.' }
        }
        'ScanCode' {
            $scanDir = Join-Path $engineRoot 'scancode'
            $scanPython = Join-Path $scanDir 'Scripts/python.exe'
            if (!(Test-Path -LiteralPath $scanPython)) {
                & python.exe -m venv $scanDir
                if ($LASTEXITCODE -ne 0) { throw 'Could not create the ScanCode Python environment.' }
            }
            & $scanPython -m pip --disable-pip-version-check install scancode-toolkit==33.0.0
            if ($LASTEXITCODE -ne 0) { throw 'ScanCode installation failed.' }
            & (Join-Path $scanDir 'Scripts/scancode.exe') --version
            if ($LASTEXITCODE -ne 0) { throw 'ScanCode installation did not pass its command-line check.' }
        }
    }
}
