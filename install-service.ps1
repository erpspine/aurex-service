param(
    [string]$InstallDirectory = 'C:\AurexAgent'
)

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent()
)

if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell prompt.'
}

$project = Join-Path $PSScriptRoot 'Aurex.SyncAgent.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishTrimmed=false `
    -o $InstallDirectory
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}

$serviceName = 'AurexSyncAgent'
$executable = Join-Path $InstallDirectory 'Aurex.SyncAgent.exe'
$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue

if ($existing) {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe config $serviceName binPath= "`"$executable`"" start= auto | Out-Null
} else {
    sc.exe create $serviceName binPath= "`"$executable`"" start= auto `
        DisplayName= "Aurex Sync Agent" | Out-Null
}

sc.exe description $serviceName "Synchronizes Aurex memberships, attendance, and turnstile commands." | Out-Null
sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Start-Service -Name $serviceName

Write-Host "Aurex Sync Agent installed and running from $InstallDirectory"
