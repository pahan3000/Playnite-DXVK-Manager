# Build + pack DxvkManager into dist\*.pext
# Double-click pack.cmd  (or: powershell -NoProfile -ExecutionPolicy Bypass -File .\pack.ps1)

param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [switch]$NoPause
)

$ErrorActionPreference = "Stop"
$ExitCode = 1

if ($PSScriptRoot) { $Root = $PSScriptRoot }
elseif ($MyInvocation.MyCommand.Path) { $Root = Split-Path -Parent $MyInvocation.MyCommand.Path }
else { $Root = (Get-Location).Path }
$Root = [System.IO.Path]::GetFullPath($Root)

$LogPath = Join-Path $Root "pack.log"
function Log([string]$m, [string]$c = "Gray") {
    switch ($c) {
        "Red"    { Write-Host $m -ForegroundColor Red }
        "Green"  { Write-Host $m -ForegroundColor Green }
        "Cyan"   { Write-Host $m -ForegroundColor Cyan }
        "Yellow" { Write-Host $m -ForegroundColor Yellow }
        default  { Write-Host $m -ForegroundColor DarkGray }
    }
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format "HH:mm:ss"), $m) } catch {}
}

try { Set-Content -LiteralPath $LogPath -Value ("pack start " + (Get-Date -Format "o")) -Encoding UTF8 } catch {}

try {
    Log ("Root: " + $Root)
    $Project = Join-Path $Root "DxvkManager.csproj"
    $Yaml    = Join-Path $Root "extension.yaml"
    $OutDir  = Join-Path $Root ("bin\" + $Configuration)
    $DistDir = Join-Path $Root "dist"
    $DllPath = Join-Path $OutDir "DxvkManager.dll"

    if (-not (Test-Path -LiteralPath $Project)) { throw ("Missing csproj: " + $Project) }

    # ---- name from yaml ----
    $version = "1.0.0"; $name = "DxvkManager"
    if (Test-Path -LiteralPath $Yaml) {
        foreach ($line in Get-Content -LiteralPath $Yaml) {
            if ($line -match '^\s*Version:\s*(.+)\s*$') { $version = $Matches[1].Trim() }
            if ($line -match '^\s*Name:\s*(.+)\s*$')    { $name = $Matches[1].Trim() }
        }
    }
    $pextBase = ($name -replace '[^\w\.\-]+', '_').Trim('_')
    if (-not $pextBase) { $pextBase = "DxvkManager" }
    $pextName = $pextBase + "_" + ($version -replace '[^\w\.\-]', '_') + ".pext"
    $pextPath = Join-Path $DistDir $pextName
    Log ("Will write: " + $pextPath)

    # ---- build ----
    if (-not $SkipBuild) {
        Log ("Building " + $Configuration + "...") "Cyan"

        $msbuild = $null
        $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
        if (Test-Path -LiteralPath $vswhere) {
            $found = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" 2>$null
            if ($found) { $msbuild = @($found)[0] }
        }
        if (-not $msbuild -or -not (Test-Path -LiteralPath $msbuild)) {
            foreach ($cand in @(
                (Join-Path $env:ProgramFiles "Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"),
                (Join-Path $env:ProgramFiles "Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"),
                (Join-Path $env:ProgramFiles "Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe")
            )) {
                if (Test-Path -LiteralPath $cand) { $msbuild = $cand; break }
            }
        }

        if ($msbuild -and (Test-Path -LiteralPath $msbuild)) {
            Log ("MSBuild: " + $msbuild)
            # Call MSBuild directly so output streams and exit code are reliable
            & $msbuild $Project /t:Restore,Build /p:Configuration=$Configuration /p:Platform=AnyCPU /restore /v:m /nologo
            if ($LASTEXITCODE -ne 0) { throw ("MSBuild failed, exit " + $LASTEXITCODE) }
        } else {
            $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
            if (-not $dotnet) { throw "No MSBuild or dotnet found." }
            Log ("dotnet: " + $dotnet) "Yellow"
            & $dotnet restore $Project --nologo
            if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed" }
            & $dotnet build $Project -c $Configuration --nologo --no-restore
            if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
        }
    } else {
        Log "SkipBuild set - using existing DLL" "Yellow"
    }

    if (-not (Test-Path -LiteralPath $DllPath)) {
        $hit = Get-ChildItem -Path (Join-Path $Root "bin") -Filter "DxvkManager.dll" -Recurse -EA SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($hit) { $DllPath = $hit.FullName; $OutDir = $hit.DirectoryName }
    }
    if (-not (Test-Path -LiteralPath $DllPath)) { throw "DxvkManager.dll not found. Build failed or output path unexpected." }
    Log ("DLL: " + $DllPath) "Green"

    # ---- stage ----
    Log "Staging for .pext..." "Cyan"
    $Stage = Join-Path $env:TEMP ("rsi_pack_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $Stage -Force | Out-Null

    try {
        Copy-Item -LiteralPath $DllPath -Destination (Join-Path $Stage "DxvkManager.dll") -Force

        $yamlSrc = $Yaml
        if (-not (Test-Path -LiteralPath $yamlSrc)) { $yamlSrc = Join-Path $OutDir "extension.yaml" }
        if (-not (Test-Path -LiteralPath $yamlSrc)) { throw "extension.yaml not found" }
        Copy-Item -LiteralPath $yamlSrc -Destination (Join-Path $Stage "extension.yaml") -Force

        # Newtonsoft.Json and any other deps
        Get-ChildItem -LiteralPath $OutDir -Filter "*.dll" -EA SilentlyContinue |
            Where-Object { $_.Name -ne "DxvkManager.dll" -and $_.Name -ne "Playnite.SDK.dll" } |
            ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination $Stage -Force
                Log ("  + " + $_.Name)
            }

        foreach ($res in @((Join-Path $OutDir "Resources"), (Join-Path $Root "Resources"))) {
            if (Test-Path -LiteralPath $res) {
                $rd = Join-Path $Stage "Resources"
                New-Item -ItemType Directory -Path $rd -Force | Out-Null
                Copy-Item (Join-Path $res "*") $rd -Recurse -Force -EA SilentlyContinue
                Log "  + Resources"
                break
            }
        }

        foreach ($tools in @((Join-Path $OutDir "Tools"), (Join-Path $Root "Tools"))) {
            if (Test-Path -LiteralPath $tools) {
                $td = Join-Path $Stage "Tools"
                New-Item -ItemType Directory -Path $td -Force | Out-Null
                Copy-Item (Join-Path $tools "*") $td -Recurse -Force -EA SilentlyContinue
                Log "  + Tools"
                break
            }
        }

        Log "Stage contents:"
        Get-ChildItem $Stage -Recurse -File | ForEach-Object {
            Log ("  " + $_.FullName.Substring($Stage.Length).TrimStart('\','/') + "  " + $_.Length + " bytes")
        }

        if (-not (Test-Path -LiteralPath $DistDir)) { New-Item -ItemType Directory -Path $DistDir -Force | Out-Null }
        if (Test-Path -LiteralPath $pextPath) { Remove-Item -LiteralPath $pextPath -Force }

        Log ("Zipping -> " + $pextPath) "Cyan"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $Stage, $pextPath,
            [System.IO.Compression.CompressionLevel]::Optimal, $false)

        if (-not (Test-Path -LiteralPath $pextPath)) { throw "pext was not created" }

        $kb = [math]::Round((Get-Item -LiteralPath $pextPath).Length / 1KB, 1)
        Log ""
        Log "========================================" "Green"
        Log ("  PEXT READY: " + $pextPath) "Green"
        Log ("  Size: " + $kb + " KB") "Green"
        Log "========================================" "Green"
        Log "Playnite -> Add-ons -> Install from file -> pick that .pext"
        $ExitCode = 0
    }
    finally {
        if (Test-Path -LiteralPath $Stage) {
            Remove-Item -LiteralPath $Stage -Recurse -Force -EA SilentlyContinue
        }
    }
}
catch {
    Log "PACK FAILED" "Red"
    Log $_.Exception.Message "Red"
    try { Add-Content -LiteralPath $LogPath -Value $_.Exception.ToString() } catch {}
    $ExitCode = 1
}

Write-Host ""
Write-Host ("Log: " + $LogPath) -ForegroundColor DarkGray
if (-not $NoPause) {
    Write-Host "Press Enter to close..." -ForegroundColor DarkGray
    try { [void](Read-Host) } catch {}
}
exit $ExitCode
