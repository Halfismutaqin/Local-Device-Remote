<#
.SYNOPSIS
    Enterprise silent deployment / uninstallation script for LDR (Local Device Remote) via GPO, SCCM, or Intune.
.EXAMPLE
    .\Deploy-EnterpriseGpo.ps1 -Action Install -InstallerPath "\\fileserver\software\LDR-Setup-1.0.0-win-x64.exe" -AutoStart
.EXAMPLE
    .\Deploy-EnterpriseGpo.ps1 -Action Uninstall
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Install", "Uninstall", "ConfigureFirewallOnly")]
    [string]$Action,

    [string]$InstallerPath = "",

    [string]$InstallDir = "$env:ProgramFiles\LDR",

    [switch]$AutoStart,

    [switch]$NoDesktopShortcut,

    [int]$DiscoveryPort = 49152,

    [int]$ControlPort = 49153
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Set-LdrFirewallRules {
    param([string]$ExePath, [int]$UdpPort, [int]$TcpPort)

    Remove-NetFirewallRule -DisplayName "LDR (Local Device Remote) - *" -ErrorAction SilentlyContinue

    New-NetFirewallRule `
        -DisplayName "LDR (Local Device Remote) - UDP Discovery" `
        -Direction Inbound `
        -Program $ExePath `
        -Protocol UDP `
        -LocalPort $UdpPort `
        -Profile Domain,Private `
        -Action Allow | Out-Null

    New-NetFirewallRule `
        -DisplayName "LDR (Local Device Remote) - TCP Remote Control" `
        -Direction Inbound `
        -Program $ExePath `
        -Protocol TCP `
        -LocalPort $TcpPort `
        -Profile Domain,Private `
        -Action Allow | Out-Null

    Write-Output "Windows Defender Firewall rules configured (Domain & Private ONLY: UDP $UdpPort, TCP $TcpPort)."
}

if (-not (Test-IsAdmin)) {
    throw "This enterprise deployment script requires Administrator privileges."
}

$exePath = Join-Path $InstallDir "LDR.exe"

switch ($Action) {
    "ConfigureFirewallOnly" {
        if (-not (Test-Path $exePath)) {
            throw "LDR.exe not found at $exePath"
        }
        Set-LdrFirewallRules -ExePath $exePath -UdpPort $DiscoveryPort -TcpPort $ControlPort
    }
    "Install" {
        if ([string]::IsNullOrWhiteSpace($InstallerPath) -or -not (Test-Path $InstallerPath)) {
            throw "Installer EXE not found: $InstallerPath"
        }

        $argsList = @(
            "/silent",
            "/allusers",
            "/firewall",
            "/dir=`"$InstallDir`""
        )
        if ($AutoStart) { $argsList += "/autostart" }
        if ($NoDesktopShortcut) { $argsList += "/nodesktop" }

        Write-Output "Installing LDR (Local Device Remote) silently to $InstallDir ..."
        $proc = Start-Process -FilePath $InstallerPath -ArgumentList $argsList -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "LDR installer exited with code $($proc.ExitCode)"
        }

        if ($DiscoveryPort -ne 49152 -or $ControlPort -ne 49153) {
            Set-LdrFirewallRules -ExePath $exePath -UdpPort $DiscoveryPort -TcpPort $ControlPort
        }

        Write-Output "LDR (Local Device Remote) enterprise deployment completed successfully."
    }
    "Uninstall" {
        if (Test-Path $exePath) {
            $proc = Start-Process -FilePath $exePath -ArgumentList "/uninstall","/silent","/allusers","/dir=`"$InstallDir`"" -Wait -PassThru
            if ($proc.ExitCode -ne 0) {
                throw "LDR uninstaller exited with code $($proc.ExitCode)"
            }
        }
        Remove-NetFirewallRule -DisplayName "LDR (Local Device Remote) - *" -ErrorAction SilentlyContinue
        Write-Output "LDR (Local Device Remote) uninstalled cleanly."
    }
}
