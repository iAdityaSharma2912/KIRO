param([long]$Ticket = 0, [switch]$Publish)

$ErrorActionPreference = 'Stop'
$appTicketBase = 274877906944L
$session = (Get-Process -Id $PID).SessionId
[int]$port = $env:NIVORA_LOCAL_PORT
if ($port -lt 1024 -or $port -gt 65535) { throw 'Invalid local Nivora port.' }
$excluded = @('TextInputHost','SearchHost','StartMenuExperienceHost','ShellExperienceHost','LockApp','codex-computer-use')
$appNames = @{
    msedge = 'Microsoft Edge'; chrome = 'Google Chrome'; firefox = 'Firefox'; Code = 'Visual Studio Code'
    WINWORD = 'Microsoft Word'; EXCEL = 'Microsoft Excel'; POWERPNT = 'Microsoft PowerPoint'; OUTLOOK = 'Microsoft Outlook'
    'ms-teams' = 'Microsoft Teams'; SystemSettings = 'Windows Settings'; plsqldev = 'PL/SQL Developer'; CalculatorApp = 'Calculator'
}

function Get-Ticket([string]$Identity) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Identity))
        return 1 + ([BitConverter]::ToInt64($hash, 0) -band 274877906943L)
    } finally { $sha.Dispose() }
}

function Get-InstalledApps {
    $entries = @(Get-StartApps -ErrorAction Stop | Where-Object {
        $_.Name -and $_.AppID -and $_.AppID -notmatch '["\r\n]' -and $_.Name -notmatch '^\s*(Uninstall|Remove |Reset )' -and $_.Name -ne 'File Explorer'
    })
    $entries += [PSCustomObject]@{ Name='File Explorer'; AppID='__phonebox_file_explorer__' }
    $entries | Sort-Object Name,AppID -Unique | ForEach-Object {
        [PSCustomObject]@{ Name = $_.Name; Ticket = ($appTicketBase + (Get-Ticket $_.AppID)); AppId = $_.AppID }
    }
}

function Initialize-Windows {
    if ('PhoneBoxActivity.Windows' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace PhoneBoxActivity {
    public class WindowInfo {
        public IntPtr Handle;
        public uint ProcessId, ChildProcessId;
        public string ClassName;
    }
    public static class Windows {
        delegate bool EnumCallback(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumCallback callback, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumCallback callback, IntPtr data);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr window);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
        [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
        public static WindowInfo[] List() {
            var windows = new List<WindowInfo>();
            EnumWindows((window, _) => {
                if (!IsWindowVisible(window) || GetWindowTextLength(window) == 0 || GetWindow(window, 4) != IntPtr.Zero) return true;
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                string kind = name.ToString();
                if (kind == "Progman" || kind == "WorkerW" || kind == "Shell_TrayWnd") return true;
                uint pid, child = 0;
                GetWindowThreadProcessId(window, out pid);
                if (kind == "ApplicationFrameWindow") {
                    EnumChildWindows(window, (handle, data) => {
                        uint candidate;
                        GetWindowThreadProcessId(handle, out candidate);
                        if (candidate == 0 || candidate == pid) return true;
                        child = candidate;
                        return false;
                    }, IntPtr.Zero);
                }
                windows.Add(new WindowInfo { Handle=window, ProcessId=pid, ChildProcessId=child, ClassName=kind });
                return true;
            }, IntPtr.Zero);
            return windows.ToArray();
        }
        public static bool Close(IntPtr window, uint expectedProcessId) {
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            return pid == expectedProcessId && IsWindowVisible(window) && PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
'@
}

function Get-OpenWindows {
    Initialize-Windows
    foreach ($window in [PhoneBoxActivity.Windows]::List()) {
        try {
            $owner = Get-Process -Id $window.ProcessId -ErrorAction Stop
            if ($owner.SessionId -ne $session -or $owner.ProcessName -in $excluded) { continue }
            if ($owner.ProcessName -eq 'explorer' -and $window.ClassName -notin @('CabinetWClass','ExploreWClass')) { continue }
            $processName = $owner.ProcessName
            if ($window.ChildProcessId) {
                $child = Get-Process -Id $window.ChildProcessId -ErrorAction SilentlyContinue
                if ($child) { $processName = $child.ProcessName }
            }
            $name = $appNames[$processName]
            if ($window.ClassName -in @('CabinetWClass','ExploreWClass')) { $name = 'File Explorer' }
            if (!$name) { $name = $processName }
            $identity = '{0}:{1}:{2}' -f $owner.Id,$owner.StartTime.ToUniversalTime().Ticks,$window.Handle.ToInt64()
            [PSCustomObject]@{ Name=$name; Ticket=(Get-Ticket $identity); Window=$window }
        } catch { continue }
    }
}

function Publish-Value([string]$Key, $Data, [int]$Lifetime) {
    $json = ConvertTo-Json -InputObject $Data -Depth 4 -Compress
    $uri = 'http://127.0.0.1:{0}/api/push/{1}?ttl={2}' -f $port,$Key,$Lifetime
    Invoke-RestMethod -UseBasicParsing -Uri $uri -Method Post -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($json)) -TimeoutSec 3 | Out-Null
}

if ($Publish) {
    $windows = @(Get-OpenWindows | Sort-Object Name,Ticket | Select-Object Name,Ticket)
    Publish-Value 'laptop-open-windows' @{ windows=$windows } 30
    $apps = $null
    try { $apps = Invoke-RestMethod -UseBasicParsing -Uri ("http://127.0.0.1:{0}/api/push/laptop-installed-apps" -f $port) -TimeoutSec 2 } catch {}
    if (!$apps -or $apps.data.version -ne 2) {
        $installed = @(Get-InstalledApps | Select-Object Name,Ticket)
        Publish-Value 'laptop-installed-apps' @{ apps=$installed; version=2 } 120
    }
    'Updated {0:HH:mm:ss}' -f (Get-Date)
} elseif ($Ticket -gt 0) {
    if ($Ticket -gt $appTicketBase) {
        $candidates = @(Get-InstalledApps | Where-Object Ticket -eq $Ticket)
        $message = 'App shortcut changed. Refresh the list.'
        if ($candidates.Count -eq 1) {
            $application = $candidates[0]
            try {
                $target = if ($application.AppId -eq '__phonebox_file_explorer__') { '/n' } else { '"shell:AppsFolder\' + $application.AppId + '"' }
                Start-Process -FilePath (Join-Path $env:WINDIR 'explorer.exe') -ArgumentList $target
                $message = 'Open requested for ' + $application.Name + '.'
            } catch { $message = 'Windows could not open that app.' }
        }
    } else {
        $candidates = @(Get-OpenWindows | Where-Object Ticket -eq $Ticket)
        $message = 'Window changed or closed. Refresh the list.'
        if ($candidates.Count -eq 1) {
            $candidate = $candidates[0]
            if ([PhoneBoxActivity.Windows]::Close($candidate.Window.Handle, $candidate.Window.ProcessId)) {
                $message = 'Close sent for ' + $candidate.Name + '. Check Windows if it asks to save.'
            } else { $message = 'Windows could not close that window.' }
        }
    }
    Publish-Value 'laptop-close-result' @{ ticket=$Ticket; message=$message } 35
}
