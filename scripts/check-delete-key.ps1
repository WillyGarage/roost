# End-to-end test of the Delete key in the palette: on the highlighted desktop row it goes
# straight to the where-do-the-windows-go stage, with no second confirmation, and Enter there
# deletes the desktop.
#
# The desktop it acts on is one it creates itself and deletes again, so the list should be
# back exactly as it was. Takes over the screen for roughly half a minute and restores the
# elevated instance at the end.
#
#   .\check-delete-key.ps1

param(
    [string]$Scratch = 'Zzscratchdesk'
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms

. (Join-Path $PSScriptRoot 'common.ps1')

$root   = Split-Path -Parent $PSScriptRoot
$exe    = Join-Path $root 'dist\Roost.exe'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$spike  = Join-Path $root 'spike\Roost.Spike'

if (-not (Test-Path $exe)) { throw "$exe not found. Run scripts\publish.ps1 first." }

Add-Type -Name D -Namespace Del -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);

'@

[Del.D]::SetProcessDPIAware() | Out-Null

$WIN = 0x5B; $CTRL = 0x11; $UP = 2

function Send-Chord([byte]$key) {
    [Del.D]::keybd_event($WIN,  0, 0,   [UIntPtr]::Zero)
    [Del.D]::keybd_event($CTRL, 0, 0,   [UIntPtr]::Zero)
    [Del.D]::keybd_event($key,  0, 0,   [UIntPtr]::Zero)
    [Del.D]::keybd_event($key,  0, $UP, [UIntPtr]::Zero)
    [Del.D]::keybd_event($CTRL, 0, $UP, [UIntPtr]::Zero)
    [Del.D]::keybd_event($WIN,  0, $UP, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 1400
}

function Send([string]$keys, [int]$pause = 700) {
    [System.Windows.Forms.SendKeys]::SendWait($keys)
    Start-Sleep -Milliseconds $pause
}

$results = @()

function Check([string]$what, [bool]$ok, [string]$detail = '') {
    $script:results += [pscustomobject]@{ Test = $what; Pass = $ok; Detail = $detail }
    if ($ok) { Write-Host "PASS  $what $detail" -ForegroundColor Green }
    else     { Write-Host "FAIL  $what $detail" -ForegroundColor Red }
}

function Desktop-Exists([string]$name) {
    $list = & $dotnet run --project $spike --no-build -- --list 2>&1
    return [bool]($list | Select-String -SimpleMatch $name)
}

Write-Host "stopping the elevated instance"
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
$current = ((& $dotnet run --project $spike --no-build -- --current 2>&1) -join ' ').Trim()

# --current prints "1. Comm  {guid}"; --switch wants the bare name.
$homeDesktop = ($current -replace '^\s*\d+\.\s*', '' -replace '\s*\{.*$', '').Trim()

Write-Host "home desktop   : $homeDesktop"
Write-Host ""

try {
    Send-Chord $key
    Send $Scratch
    Send '{ENTER}' 2500

    $created = Desktop-Exists $Scratch
    Check "scratch desktop created" $created

    # Without this the delete check below passes for the wrong reason: a desktop that was
    # never created is also a desktop that is not there afterwards.
    if (-not $created) { throw "cannot test the desktop delete, the scratch desktop was never created" }

    & $dotnet run --project $spike --no-build -- --switch $homeDesktop | Out-Null
    Start-Sleep -Seconds 1

    Send-Chord $key
    Send $Scratch
    Send '{DELETE}' 900
    Send '{ENTER}' 2000
    Send '{ESC}' 700

    Check "Delete on a desktop row deletes it" (-not (Desktop-Exists $Scratch))
}
finally {
    Write-Host ""
    Write-Host "cleaning up"

    & $dotnet run --project $spike --no-build -- --switch $homeDesktop | Out-Null
    Start-Sleep -Milliseconds 800

    if (Desktop-Exists $Scratch) {
        & $dotnet run --project $spike --no-build -- --delete $Scratch | Out-Null
    }

    Get-Process Roost -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill() }
    Start-Sleep -Seconds 1

    Write-Host "restoring the elevated logon task"
    & (Join-Path $PSScriptRoot 'publish.ps1') | Out-Null
}

Write-Host ""
$results | Format-Table -AutoSize

if ($results | Where-Object { -not $_.Pass }) {
    Get-Content (Join-Path $env:LOCALAPPDATA "Roost\logs\roost-$(Get-Date -Format yyyyMMdd).log") -Tail 20
    exit 1
}

Write-Host "all green" -ForegroundColor Green
