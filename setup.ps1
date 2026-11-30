[CmdletBinding()]
param([switch]$Android, [switch]$Launch)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$destination = Join-Path $repo 'artifacts\windows'
$project = Join-Path $repo 'agent\PhoneBox.Agent\PhoneBox.Agent.csproj'
dotnet publish $project -c Release -f net10.0-windows10.0.19041.0 -o $destination
if ($LASTEXITCODE -ne 0) { throw 'The Windows agent build failed.' }
if ($Android) {
    Push-Location (Join-Path $repo 'android')
    try {
        .\gradlew.bat :app:assembleDebug
        if ($LASTEXITCODE -ne 0) { throw 'The Android build failed.' }
    } finally { Pop-Location }
}
$agent = Join-Path $destination 'PhoneBoxAgent.exe'
Write-Output "Nivora desktop agent: $agent"
if ($Launch) { Start-Process -FilePath $agent -WindowStyle Hidden }
