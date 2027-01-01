<#
.SYNOPSIS
    Publishes Flowpull framework-dependent and self-contained win-x64 release packages.
.PARAMETER Version
    Version label embedded in output folder/zip/installer names (default: 1.0.0).
.PARAMETER SkipExtension
    Skips building the TypeScript Chromium MV3 extension.
.PARAMETER CreateZip
    Creates distributable ZIP archives and updates SHA256SUMS.txt inside artifacts/.
.PARAMETER CreateInstaller
    Builds Inno Setup 6 installers (Standalone and Framework-Dependent) and updates SHA256SUMS.txt inside artifacts/.
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [switch]$SkipExtension,
    [switch]$CreateZip,
    [switch]$CreateInstaller
)

$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..")).Path
$ArtifactsDir = Join-Path $RepoRoot "artifacts"

$LocalDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
$Dotnet = if (Test-Path $LocalDotnet) { $LocalDotnet } else { "dotnet" }

$AppProj = Join-Path $RepoRoot "src\Flowpull.App\Flowpull.App.csproj"
$HostProj = Join-Path $RepoRoot "src\Flowpull.NativeHost\Flowpull.NativeHost.csproj"
$ExtensionDir = Join-Path $RepoRoot "extension"

if (-not $SkipExtension) {
    Write-Host "=== Building Chromium MV3 extension ==="
    Push-Location $ExtensionDir
    try {
        & npm.cmd run build
        if ($LASTEXITCODE -ne 0) { throw "Extension TypeScript build failed." }
    }
    finally {
        Pop-Location
    }
}

New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null

function Copy-CommonExtras {
    param([string]$TargetDir)
    Copy-Item (Join-Path $RepoRoot "LICENSE") -Destination $TargetDir -Force
    Copy-Item (Join-Path $RepoRoot "THIRD_PARTY_NOTICES.md") -Destination $TargetDir -Force
    Copy-Item (Join-Path $RepoRoot "scripts\register-native-host.ps1") -Destination $TargetDir -Force

    $extOut = Join-Path $TargetDir "extension"
    New-Item -ItemType Directory -Path $extOut -Force | Out-Null
    Copy-Item (Join-Path $ExtensionDir "manifest.json") -Destination $extOut -Force
    Copy-Item (Join-Path $ExtensionDir "popup.html") -Destination $extOut -Force
    if (Test-Path (Join-Path $ExtensionDir "dist")) {
        Copy-Item (Join-Path $ExtensionDir "dist") -Destination $extOut -Recurse -Force
    }
    if (Test-Path (Join-Path $ExtensionDir "icons")) {
        Copy-Item (Join-Path $ExtensionDir "icons") -Destination $extOut -Recurse -Force
    }
}

# 1. Framework-dependent win-x64
$FdDir = Join-Path $ArtifactsDir "Flowpull-v$Version-win-x64"
if (Test-Path $FdDir) { Remove-Item $FdDir -Recurse -Force }
Write-Host "=== Publishing framework-dependent win-x64 ==="
& $Dotnet publish $AppProj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -o $FdDir
if ($LASTEXITCODE -ne 0) { throw "Framework-dependent App publish failed." }
& $Dotnet publish $HostProj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -o $FdDir
if ($LASTEXITCODE -ne 0) { throw "Framework-dependent NativeHost publish failed." }
Copy-CommonExtras -TargetDir $FdDir

# 2. Self-contained standalone win-x64
$ScDir = Join-Path $ArtifactsDir "Flowpull-v$Version-win-x64-standalone"
if (Test-Path $ScDir) { Remove-Item $ScDir -Recurse -Force }
Write-Host "=== Publishing self-contained standalone win-x64 ==="
& $Dotnet publish $AppProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $ScDir
if ($LASTEXITCODE -ne 0) { throw "Self-contained App publish failed." }
& $Dotnet publish $HostProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o $ScDir
if ($LASTEXITCODE -ne 0) { throw "Self-contained NativeHost publish failed." }
Copy-CommonExtras -TargetDir $ScDir

if ($CreateZip) {
    Write-Host "=== Creating portable ZIP archives ==="
    $FdZip = Join-Path $ArtifactsDir "Flowpull-v$Version-win-x64-portable.zip"
    $ScZip = Join-Path $ArtifactsDir "Flowpull-v$Version-win-x64-standalone-portable.zip"
    if (Test-Path $FdZip) { Remove-Item $FdZip -Force }
    if (Test-Path $ScZip) { Remove-Item $ScZip -Force }

    Compress-Archive -Path (Join-Path $FdDir "*") -DestinationPath $FdZip -CompressionLevel Optimal
    Compress-Archive -Path (Join-Path $ScDir "*") -DestinationPath $ScZip -CompressionLevel Optimal
}

$InstallerFiles = @()
if ($CreateInstaller) {
    Write-Host "=== Building Inno Setup 6 installers ==="
    $IsccCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $Iscc = $null
    foreach ($candidate in $IsccCandidates) {
        if (Test-Path $candidate) {
            $Iscc = $candidate
            break
        }
    }
    if (-not $Iscc) {
        $isccCmd = Get-Command iscc -ErrorAction SilentlyContinue
        if ($isccCmd) { $Iscc = $isccCmd.Source }
    }
    if (-not $Iscc) {
        throw "Inno Setup 6 compiler (ISCC.exe) not found. Install JRSoftware.InnoSetup first."
    }

    $IssPath = Join-Path $RepoRoot "installer\Flowpull.iss"
    if (-not (Test-Path $IssPath)) {
        throw "Installer script not found at $IssPath"
    }

    $StageDir = Join-Path $ArtifactsDir "_installer-stage-standalone"
    try {
        if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
        New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

        Write-Host "--- Staging shared-runtime self-contained build for installer ---"
        & $Dotnet publish $HostProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $StageDir
        if ($LASTEXITCODE -ne 0) { throw "Installer staging NativeHost publish failed." }
        & $Dotnet publish $AppProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $StageDir
        if ($LASTEXITCODE -ne 0) { throw "Installer staging App publish failed." }
        Copy-CommonExtras -TargetDir $StageDir

        $StandaloneSetupBase = "Flowpull-v$Version-win-x64-Setup"
        Write-Host "--- Compiling $StandaloneSetupBase.exe ---"
        & $Iscc "/DAppVersion=$Version" "/DSourceDir=$StageDir" "/DOutputDir=$ArtifactsDir" "/DOutputBaseFilename=$StandaloneSetupBase" "/DEditionLabel=Standalone" "/DRepoRoot=$RepoRoot" $IssPath
        if ($LASTEXITCODE -ne 0) { throw "Standalone installer compilation failed." }
        $InstallerFiles += (Join-Path $ArtifactsDir "$StandaloneSetupBase.exe")

        $FdSetupBase = "Flowpull-v$Version-win-x64-FrameworkDependent-Setup"
        Write-Host "--- Compiling $FdSetupBase.exe ---"
        & $Iscc "/DAppVersion=$Version" "/DSourceDir=$FdDir" "/DOutputDir=$ArtifactsDir" "/DOutputBaseFilename=$FdSetupBase" "/DEditionLabel=Framework-Dependent" "/DRepoRoot=$RepoRoot" $IssPath
        if ($LASTEXITCODE -ne 0) { throw "Framework-dependent installer compilation failed." }
        $InstallerFiles += (Join-Path $ArtifactsDir "$FdSetupBase.exe")
    }
    finally {
        if (Test-Path $StageDir) {
            Remove-Item $StageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($CreateZip -or $CreateInstaller) {
    Write-Host "=== Updating SHA256SUMS.txt ==="
    $DistNames = @(
        "Flowpull-v$Version-win-x64-portable.zip",
        "Flowpull-v$Version-win-x64-standalone-portable.zip",
        "Flowpull-v$Version-win-x64-Setup.exe",
        "Flowpull-v$Version-win-x64-FrameworkDependent-Setup.exe"
    )
    $sumLines = @()
    foreach ($name in $DistNames) {
        $filePath = Join-Path $ArtifactsDir $name
        if (Test-Path $filePath) {
            $hash = (Get-FileHash -Path $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
            $sumLines += "$hash  $name"
        }
    }
    [System.IO.File]::WriteAllLines((Join-Path $ArtifactsDir "SHA256SUMS.txt"), $sumLines)
}

Write-Host ""
Write-Host "=== Publish Summary ==="
foreach ($dir in @($FdDir, $ScDir)) {
    $totalBytes = (Get-ChildItem $dir -Recurse -File | Measure-Object -Property Length -Sum).Sum
    $mb = [Math]::Round($totalBytes / 1MB, 2)
    Write-Host ("  {0} : {1} MB" -f (Split-Path -Leaf $dir), $mb)
}
if ($CreateZip) {
    Get-ChildItem $ArtifactsDir -Filter "*.zip" | ForEach-Object {
        Write-Host ("  {0} : {1} MB" -f $_.Name, [Math]::Round($_.Length / 1MB, 2))
    }
}
if ($CreateInstaller) {
    foreach ($inst in $InstallerFiles) {
        if (Test-Path $inst) {
            $item = Get-Item $inst
            Write-Host ("  {0} : {1} MB" -f $item.Name, [Math]::Round($item.Length / 1MB, 2))
        }
    }
}
Write-Host "Done."
