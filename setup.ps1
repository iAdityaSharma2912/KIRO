[CmdletBinding()]
param(
    [switch]$Android,
    [switch]$Launch,
    [switch]$StartWithWindows,
    [ValidateRange(1024,65535)][int]$Port = 8765
)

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
if ($StartWithWindows) {
    $startup = [Environment]::GetFolderPath('Startup')
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $startup 'Nivora.lnk'))
    $shortcut.TargetPath = $agent
    $shortcut.Arguments = "--port $Port"
    $shortcut.WorkingDirectory = $destination
    $shortcut.WindowStyle = 7
    $shortcut.Save()
    Write-Output 'Nivora will start when you sign in to Windows.'
}
if ($Launch) {
    $dashboard = "http://127.0.0.1:$Port/"
    Start-Process -FilePath $agent -ArgumentList @('--port', $Port) -WindowStyle Hidden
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
    throw "Nivora Dashboard did not respond on port $Port. Check whether another agent is using that port."
}
