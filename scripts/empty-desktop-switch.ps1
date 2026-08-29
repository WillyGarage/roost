# Regression test for the two failures reported on 2026-08-29:
#
#   1. "Type a name, Enter" created the desktop but stayed put. So did picking that same
#      desktop out of the list afterwards. The log said the switch succeeded both times.
#
#      Root cause: SwitchTo anchors the foreground on a window belonging to the
#      destination, or the palette's close restores activation to the window that was
#      focused when the hotkey fired - which lives on the desktop we just left, and
#      activating it switches Windows straight back. An empty destination had no window to
#      anchor on and the old code treated that as "nothing to defend against". A brand new
#      desktop is always empty, so create-and-go never worked.
#
#   2. Hotkey, Enter was supposed to be a toggle back to the desktop you came from, the way
#      Alt+Tab returns to the last window. The current desktop was not excluded from the
#      recent block, so as soon as it reached the head of that list the top row was the
#      desktop you were already on and Enter did nothing.
#
# Both need a real switch to a real empty desktop, so this takes over the screen for about
# forty seconds and then puts everything back, scratch desktop deleted.
#
#   .\empty-desktop-switch.ps1

param(
    [string]$Scratch = 'Roost Scratch'
)

. (Join-Path $PSScriptRoot 'common.ps1')

$ErrorActionPreference = 'Stop'

$root   = Split-Path -Parent $PSScriptRoot
$exe    = Join-Path $root 'dist\Roost.exe'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$spike  = Join-Path $root 'spike\Roost.Spike'

if (-not (Test-Path $exe)) { throw "$exe not found. Run scripts\publish.ps1 first." }

function Get-Current { ((& $dotnet run --project $spike --no-build -- --current 2>&1) -join ' ').Trim() }

Add-Type -AssemblyName System.Windows.Forms

Add-Type -Name K -Namespace Empty -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
'@

$WIN = 0x5B; $CTRL = 0x11; $UP = 2

function Send-Chord([byte]$key) {
    [Empty.K]::keybd_event($WIN,  0, 0,   [UIntPtr]::Zero)
    [Empty.K]::keybd_event($CTRL, 0, 0,   [UIntPtr]::Zero)
    [Empty.K]::keybd_event($key,  0, 0,   [UIntPtr]::Zero)
    [Empty.K]::keybd_event($key,  0, $UP, [UIntPtr]::Zero)
    [Empty.K]::keybd_event($CTRL, 0, $UP, [UIntPtr]::Zero)
    [Empty.K]::keybd_event($WIN,  0, $UP, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 1200
}

# SendKeys rather than synthetic scancodes: the palette's search box takes the former and
# ignores KEYEVENTF_UNICODE from the latter. See CLAUDE.md.
function Send-Text([string]$t) {
    [System.Windows.Forms.SendKeys]::SendWait($t)
    Start-Sleep -Milliseconds 500
}

function Send-Enter { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}'); Start-Sleep -Seconds 3 }

$results = @()

function Check([string]$what, [string]$expected) {
    $now = Get-Current
    $ok  = $now -like "*$expected*"
    $script:results += [pscustomobject]@{ Test = $what; Expected = $expected; Got = $now; Pass = $ok }

    if ($ok) { Write-Host "PASS  $what -> $now" -ForegroundColor Green }
    else     { Write-Host "FAIL  $what -> expected '$expected', got '$now'" -ForegroundColor Red }
}

# Synthetic input cannot reach the elevated logon instance, so run an unelevated one for
# the duration and put the real one back at the end.
Write-Host "stopping the elevated instance"

# Both of these are chatty on stderr when there is nothing left to stop, and PowerShell
# turns a native command's stderr into a terminating error under ErrorActionPreference
# 'Stop'. Their failures are all benign: the whole point is to end up with no Roost.
& {
    $ErrorActionPreference = 'Continue'
    schtasks /end /tn Roost 2>&1 | Out-Null
    Start-Sleep -Seconds 1
    Get-Process Roost -ErrorAction SilentlyContinue |
        ForEach-Object { taskkill /PID $_.Id /F 2>&1 | Out-Null }
}
Start-Sleep -Seconds 1

Write-Host "starting an unelevated Roost"
Start-Process -FilePath $exe | Out-Null
Start-Sleep -Seconds 4

$cfg  = Get-RoostConfig
$key  = Get-ChordKey $cfg.MoveWindowHotkey
$homeDesktop = Get-Current

Write-Host "hotkey         : $($cfg.MoveWindowHotkey)"
Write-Host "home desktop   : $homeDesktop"
Write-Host ""

try {
    # 1. Create a desktop by name and go there. The new desktop is empty, which is the case
    #    that used to switch and immediately snap back.
    Send-Chord $key
    Send-Text $Scratch
    Send-Enter
    Check "create-and-go lands on the new desktop" $Scratch

    # 2. Hotkey, Enter with no typing: the top row must be where we came from.
    Send-Chord $key
    Send-Enter
    Check "hotkey+Enter goes back" $homeDesktop

    # 3. And again, the other way. This is the leg that was dead: the desktop we are on had
    #    reached the head of the recent list, so the top row was itself.
    Send-Chord $key
    Send-Enter
    Check "hotkey+Enter returns (repeatable toggle)" $Scratch

    # 4. Once more home, to prove it keeps alternating rather than working once.
    Send-Chord $key
    Send-Enter
    Check "hotkey+Enter toggles back again" $homeDesktop
}
finally {
    Write-Host ""
    Write-Host "cleaning up"

    & $dotnet run --project $spike --no-build -- --switch $homeDesktop  | Out-Null
    Start-Sleep -Milliseconds 800
    & $dotnet run --project $spike --no-build -- --delete $Scratch | Out-Null

    Get-Process Roost -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill() }
    Start-Sleep -Seconds 1

    Write-Host "restoring the elevated logon task"
    & (Join-Path $PSScriptRoot 'publish.ps1') | Out-Null

    Write-Host "restored to    : $(Get-Current)"
}

Write-Host ""
$results | Format-Table -AutoSize

if ($results | Where-Object { -not $_.Pass }) {
    Write-Host "=== recent log ===" -ForegroundColor Yellow
    Get-Content (Join-Path $env:LOCALAPPDATA "Roost\logs\roost-$(Get-Date -Format yyyyMMdd).log") -Tail 25
    exit 1
}

Write-Host "all green" -ForegroundColor Green
