# End-to-end test of the Delete key in the palette:
#
#   * on a WINDOW row it asks first, then closes the window
#   * Esc at the confirmation leaves the window alone
#   * on a DESKTOP row it goes straight to the where-do-the-windows-go stage, no
#     second confirmation
#
# Everything it acts on is scratch: a Character Map window it launches itself, and a desktop
# it creates and then deletes. It never touches a window that was already open. Takes over
# the screen for roughly a minute and restores the elevated instance at the end.
#
#   .\check-delete-key.ps1

param(
    [string]$Scratch = 'Zzscratchdesk',
    [string]$Shot    = 'C:\Users\bill\dev\roost\dist\roost-confirm.png'
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool GetWindowRect(System.IntPtr h, out RECT r);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool IsWindowVisible(System.IntPtr h);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(System.IntPtr h);

    public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumProc cb, System.IntPtr p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int GetWindowTextW(System.IntPtr h, System.Text.StringBuilder s, int n);

    public struct RECT { public int Left, Top, Right, Bottom; }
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

function Get-PaletteRect([uint32]$rpid) {
    $best = $null

    $cb = [Del.D+EnumProc]{
        param($h, $p)
        if (-not [Del.D]::IsWindowVisible($h)) { return $true }

        $owner = [uint32]0
        [Del.D]::GetWindowThreadProcessId($h, [ref]$owner) | Out-Null
        if ($owner -ne $rpid) { return $true }

        $r = New-Object Del.D+RECT
        if (-not [Del.D]::GetWindowRect($h, [ref]$r)) { return $true }
        if (($r.Bottom - $r.Top) -lt 100 -or ($r.Right - $r.Left) -lt 100) { return $true }

        $script:best = $r
        return $false
    }

    [Del.D]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
    return $script:best
}

function Save-Shot([uint32]$rpid, [string]$path, [int]$maxW = 1000) {
    $r = Get-PaletteRect $rpid
    if (-not $r) { Write-Warning "no palette to capture"; return }

    $w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $h))
    $g.Dispose()

    if ($w -gt $maxW) {
        $sh = [int]($h * $maxW / $w)
        $small = New-Object System.Drawing.Bitmap $maxW, $sh
        $sg = [System.Drawing.Graphics]::FromImage($small)
        $sg.InterpolationMode = 'HighQualityBicubic'
        $sg.DrawImage($bmp, 0, 0, $maxW, $sh)
        $sg.Dispose(); $bmp.Dispose(); $bmp = $small
    }

    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "screenshot $path"
}

$results = @()

function Check([string]$what, [bool]$ok, [string]$detail = '') {
    $script:results += [pscustomobject]@{ Test = $what; Pass = $ok; Detail = $detail }
    if ($ok) { Write-Host "PASS  $what $detail" -ForegroundColor Green }
    else     { Write-Host "FAIL  $what $detail" -ForegroundColor Red }
}

# The test types a search and then presses Delete on whatever came top. That is only safe
# if the search can match nothing but our own scratch window, so count the candidates first
# and refuse to run rather than close something of the user's.
function Count-WindowsTitled([string]$fragment) {
    $n = 0

    $cb = [Del.D+EnumProc]{
        param($h, $p)
        if (-not [Del.D]::IsWindowVisible($h)) { return $true }

        $t = New-Object System.Text.StringBuilder 512
        [Del.D]::GetWindowTextW($h, $t, 512) | Out-Null

        if ($t.ToString() -like "*$fragment*") { $script:n++ }
        return $true
    }

    [Del.D]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
    return $script:n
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
$roost = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 4

$cfg  = Get-RoostConfig
$key  = Get-ChordKey $cfg.MoveWindowHotkey
$current = ((& $dotnet run --project $spike --no-build -- --current 2>&1) -join ' ').Trim()

# --current prints "1. Comm  {guid}"; --switch wants the bare name.
$homeDesktop = ($current -replace '^\s*\d+\.\s*', '' -replace '\s*\{.*$', '').Trim()

Write-Host "home desktop   : $homeDesktop"
Write-Host ""

try {
    # ---- window close: Esc keeps it -------------------------------------------------
    $map = Start-Process (Join-Path $env:SystemRoot 'System32\charmap.exe') -PassThru
    Start-Sleep -Seconds 3
    $matches = Count-WindowsTitled 'Character Map'

    if ($matches -ne 1) {
        throw "'Character Map' matches $matches visible windows, not just the scratch one. " +
              "Close the others and re-run; this test will not press Delete on an ambiguous search."
    }

    [Del.D]::SetForegroundWindow($map.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 600

    Send-Chord $key
    Send 'Character Map'
    Send '{DELETE}' 900

    Save-Shot ([uint32]$roost.Id) $Shot

    Send '{ESC}' 700
    Send '{ESC}' 900

    $map.Refresh()
    Check "Esc at the confirmation keeps the window" (-not $map.HasExited)

    # ---- window close: Enter closes it ----------------------------------------------
    [Del.D]::SetForegroundWindow($map.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 600

    Send-Chord $key
    Send 'Character Map'
    Send '{DELETE}' 900
    Send '{ENTER}' 2500

    # The palette stays open after a close, by design, so dismiss it before the next chord.
    # Pressing the hotkey on top of an open palette is a toggle, not a fresh open, and the
    # rest of the script would silently be typing into nothing.
    Send '{ESC}' 900

    $map.Refresh()
    Check "Delete then Enter closes the window" $map.HasExited

    if (-not $map.HasExited) { $map.Kill() }

    # ---- desktop delete: no confirmation, straight to the move stage -----------------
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

    Get-Process charmap -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill() }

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
