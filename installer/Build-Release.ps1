<#
.SYNOPSIS
    Builds optimized, compact Release packages for LDR (Local Device Remote):
    1. Single-file compressed self-contained LDR.exe (dist/LDR-<ver>-win-x64/LDR.exe)
    2. Portable ZIP archive (dist/LDR-<ver>-win-x64-portable.zip)
    3. Compact single-file Windows Setup Installer EXE (dist/LDR-Setup-<ver>-win-x64.exe)
    4. Windows MSIX package via Windows SDK makeappx.exe (dist/LDR-<ver>-win-x64.msix)
    5. SHA-256 checksums file (dist/SHA256SUMS.txt)
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$NoRestore,
    [switch]$SkipInstallerExe,
    [switch]$SkipMsix
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$distDir = Join-Path $repoRoot "dist"
$appProject = Join-Path $repoRoot "src\RemoteDesk.App\RemoteDesk.App.csproj"
$publishAppDir = Join-Path $distDir "LDR-$Version-$Runtime"
$portableZipPath = Join-Path $distDir "LDR-$Version-$Runtime-portable.zip"
$setupExePath = Join-Path $distDir "LDR-Setup-$Version-$Runtime.exe"
$msixStagingDir = Join-Path $distDir "_msix-staging"
$msixOutputPath = Join-Path $distDir "LDR-$Version-$Runtime.msix"

function Find-MakeAppx {
    $cmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $kitsRoot = "C:\Program Files (x86)\Windows Kits\10\bin"
    if (Test-Path $kitsRoot) {
        $candidates = Get-ChildItem -Path $kitsRoot -Directory |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName "x64\makeappx.exe" } |
            Where-Object { Test-Path $_ }
        if ($candidates) { return @($candidates)[0] }
    }
    return $null
}

Write-Output "=== LDR (Local Device Remote) Optimized Release Build v$Version ($Runtime) ==="

# Ensure icon and MSIX PNG assets exist
$appIcon = Join-Path $repoRoot "src\RemoteDesk.App\Assets\ldr.ico"
if (-not (Test-Path $appIcon)) {
    & (Join-Path $PSScriptRoot "Generate-BrandAssets.ps1") -RepoRoot $repoRoot
}

if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

# 1. Publish compressed single-file self-contained LDR.exe (en;id only)
Write-Output "[1/5] Publishing compact single-file LDR.exe ($Configuration, $Runtime, compressed self-contained)..."
if (Test-Path $publishAppDir) { Remove-Item -Recurse -Force $publishAppDir }

$appPublishArgs = @(
    "publish", $appProject,
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:PublishReadyToRun=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:UseSharedCompilation=false",
    "-m:1", "-nr:false",
    "-o", $publishAppDir
)
if ($NoRestore) { $appPublishArgs += "--no-restore" }

& dotnet @appPublishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for RemoteDesk.App (exit $LASTEXITCODE)." }

$publishedExe = Join-Path $publishAppDir "LDR.exe"
if (-not (Test-Path $publishedExe)) {
    throw "Expected single-file binary not found at $publishedExe"
}

# 2. Build Portable ZIP
Write-Output "[2/5] Creating portable ZIP archive..."
if (Test-Path $portableZipPath) { Remove-Item -Force $portableZipPath }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishAppDir,
    $portableZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

# 3. Create Unified Single-File Setup Installer EXE (zero runtime duplication)
if (-not $SkipInstallerExe) {
    Write-Output "[3/5] Creating compact single-file Windows Setup EXE ($setupExePath)..."
    Copy-Item -Path $publishedExe -Destination $setupExePath -Force
}
else {
    Write-Output "[3/5] Skipping Installer EXE (-SkipInstallerExe)."
}

# 4. Package MSIX using Windows SDK makeappx.exe
if (-not $SkipMsix) {
    Write-Output "[4/5] Packaging compact MSIX ($msixOutputPath)..."
    $makeAppx = Find-MakeAppx
    if ($null -eq $makeAppx) {
        Write-Warning "makeappx.exe not found in Windows SDK; skipping MSIX generation."
    }
    else {
        if (Test-Path $msixStagingDir) { Remove-Item -Recurse -Force $msixStagingDir }
        New-Item -ItemType Directory -Path (Join-Path $msixStagingDir "app") -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $msixStagingDir "Assets") -Force | Out-Null

        Copy-Item -Path (Join-Path $repoRoot "installer\msix\AppxManifest.xml") -Destination (Join-Path $msixStagingDir "AppxManifest.xml") -Force
        Copy-Item -Path (Join-Path $repoRoot "installer\msix\Assets\*") -Destination (Join-Path $msixStagingDir "Assets") -Force
        Copy-Item -Path (Join-Path $publishAppDir "*") -Destination (Join-Path $msixStagingDir "app") -Recurse -Force

        if (Test-Path $msixOutputPath) { Remove-Item -Force $msixOutputPath }
        & $makeAppx pack /d $msixStagingDir /p $msixOutputPath /o
        if ($LASTEXITCODE -ne 0) { throw "makeappx.exe failed (exit $LASTEXITCODE)." }

        Remove-Item -Recurse -Force $msixStagingDir
    }
}
else {
    Write-Output "[4/5] Skipping MSIX (-SkipMsix)."
}

# 5. Generate SHA-256 Checksums
Write-Output "[5/5] Generating SHA256SUMS.txt..."
$checksumFile = Join-Path $distDir "SHA256SUMS.txt"
$artifacts = @($publishedExe, $portableZipPath, $setupExePath, $msixOutputPath) | Where-Object { Test-Path $_ }
$lines = foreach ($file in $artifacts) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $file)"
}
Set-Content -Path $checksumFile -Value $lines -Encoding UTF8

Write-Output ""
Write-Output "=== Optimized Release Build Complete ==="
foreach ($file in $artifacts) {
    $sizeMb = [Math]::Round((Get-Item $file).Length / 1MB, 2)
    Write-Output ("  {0,-42} {1,8} MB" -f (Split-Path -Leaf $file), $sizeMb)
}
Write-Output "  Checksums: $checksumFile"
