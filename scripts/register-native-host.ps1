<#
.SYNOPSIS
    Registers or unregisters the Flowpull Chromium Native Messaging host for the current user (HKCU, no admin required).
.DESCRIPTION
    Supports Chrome, Microsoft Edge, Brave, and Vivaldi.
.PARAMETER ExtensionId
    The 32-character Chromium extension ID shown on chrome://extensions (required unless -Unregister is used).
.PARAMETER HostExePath
    Optional explicit path to Flowpull.NativeHost.exe. Automatically discovered from build/publish outputs if omitted.
.PARAMETER Unregister
    Removes the HKCU registry entries and manifest file.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$ExtensionId,

    [Parameter(Mandatory = $false)]
    [string]$HostExePath,

    [switch]$Unregister
)

$ErrorActionPreference = "Stop"

$HostName = "com.flowpull.native_host"
$ManifestDir = Join-Path $env:LOCALAPPDATA "Flowpull"
$ManifestPath = Join-Path $ManifestDir "$HostName.json"

$BrowserRegistryPaths = @(
    "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName",
    "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$HostName",
    "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$HostName",
    "HKCU:\Software\Vivaldi\NativeMessagingHosts\$HostName"
)

if ($Unregister) {
    foreach ($regPath in $BrowserRegistryPaths) {
        if (Test-Path $regPath) {
            Remove-Item -Path $regPath -Force
            Write-Host "Removed registry key: $regPath"
        }
    }

    if (Test-Path $ManifestPath) {
        Remove-Item -Path $ManifestPath -Force
        Write-Host "Removed manifest: $ManifestPath"
    }

    Write-Host "Flowpull Native Messaging host unregistered."
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
    throw "Please specify -ExtensionId <32-char-id> from chrome://extensions (or use -Unregister)."
}

$ExtensionId = $ExtensionId.Trim().ToLowerInvariant()
if ($ExtensionId -notmatch '^[a-p]{32}$') {
    Write-Warning "ExtensionId '$ExtensionId' does not match the standard 32-char Chromium [a-p] format. Continuing anyway."
}

if ([string]::IsNullOrWhiteSpace($HostExePath)) {
    $ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $RepoRoot = Resolve-Path (Join-Path $ScriptDir "..")
    $Candidates = @(
        (Join-Path $ScriptDir "Flowpull.NativeHost.exe"),
        (Join-Path $RepoRoot "src\Flowpull.NativeHost\bin\Release\net10.0\Flowpull.NativeHost.exe"),
        (Join-Path $RepoRoot "src\Flowpull.NativeHost\bin\Debug\net10.0\Flowpull.NativeHost.exe"),
        (Join-Path $RepoRoot "artifacts\win-x64\Flowpull.NativeHost.exe")
    )

    foreach ($c in $Candidates) {
        if (Test-Path $c) {
            $HostExePath = (Resolve-Path $c).Path
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($HostExePath) -or -not (Test-Path $HostExePath)) {
    throw "Could not find Flowpull.NativeHost.exe. Build Flowpull.sln first or pass -HostExePath."
}

$HostExePath = (Resolve-Path $HostExePath).Path

if (-not (Test-Path $ManifestDir)) {
    New-Item -ItemType Directory -Path $ManifestDir -Force | Out-Null
}

$ManifestObj = [ordered]@{
    name            = $HostName
    description     = "Flowpull Native Messaging Host"
    path            = $HostExePath
    type            = "stdio"
    allowed_origins = @("chrome-extension://$ExtensionId/")
}

$ManifestJson = $ManifestObj | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($ManifestPath, $ManifestJson, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Wrote manifest: $ManifestPath"

foreach ($regPath in $BrowserRegistryPaths) {
    if (-not (Test-Path $regPath)) {
        New-Item -Path $regPath -Force | Out-Null
    }

    Set-ItemProperty -Path $regPath -Name "(Default)" -Value $ManifestPath
    Write-Host "Registered: $regPath"
}

Write-Host ""
Write-Host "Flowpull Native Messaging host registered successfully for Chrome, Edge, Brave, and Vivaldi."
Write-Host "Host binary: $HostExePath"
Write-Host "Allowed origin: chrome-extension://$ExtensionId/"
