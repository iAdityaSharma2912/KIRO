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
$agent = Join-Path $destination 'NivoraAgent.exe'
Write-Output "Nivora desktop agent: $agent"
if ($Launch) {
    $dashboard = 'http://127.0.0.1:8765/'
    Start-Process -FilePath $agent -WindowStyle Hidden
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        try {
            $response = Invoke-WebRequest -Uri $dashboard -UseBasicParsing -TimeoutSec 2
            if ($response.Content -match '<title>Nivora Dashboard</title>') {
                Start-Process $dashboard
                return
            }
        } catch {
            Start-Sleep -Seconds 1
        }
    }
    throw 'Nivora Dashboard did not respond on port 8765. Check whether another agent is using that port.'
}
