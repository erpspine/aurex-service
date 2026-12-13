$ErrorActionPreference = 'Stop'
$env:NUGET_PACKAGES = Join-Path $env:USERPROFILE '.nuget\packages'

$project = Join-Path $PSScriptRoot 'Aurex.SyncAgent.csproj'
dotnet publish $project -p:PublishProfile=win-x64 -p:NuGetAudit=false

if ($LASTEXITCODE -ne 0) {
    throw 'Aurex Sync Agent publish failed.'
}

$executable = Join-Path $PSScriptRoot 'publish\win-x64\Aurex.SyncAgent.exe'
Write-Host "Executable created: $executable"
