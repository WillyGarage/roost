# Opens the palette once on a chosen monitor and reports whether it fits inside that
# monitor's work area, with a screenshot of what landed.
#
# Driving the palette needs an unelevated instance (synthetic input cannot reach the
# elevated logon task), so this stops that task, tests, and runs publish.ps1 to put it back.
# Takes over the screen for roughly fifteen seconds.
#
#   .\check-palette-fit.ps1                 # whichever monitor the mouse is on
#   .\check-palette-fit.ps1 -Monitor 1      # by index, 1-based, as listed at startup

param(
    [int]$Monitor = 0,
    [string]$Shot = "$env:TEMP\roost-palette.png"
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$exe  = Join-Path $root 'dist\Roost.exe'

if (-not (Test-Path $exe)) { throw "$exe not found. Run scripts\publish.ps1 first." }

Add-Type -Name F -Namespace Fit -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool GetWindowRect(System.IntPtr h, out RECT r);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern System.IntPtr MonitorFromWindow(System.IntPtr h, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool GetMonitorInfoW(System.IntPtr h, ref MONITORINFO mi);

    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(System.IntPtr h, int t, out uint x, out uint y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool IsWindowVisible(System.IntPtr h);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetWindowPos(System.IntPtr h, System.IntPtr after,
        int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(System.IntPtr h);

    public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumProc cb, System.IntPtr p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);

    public struct RECT { public int Left, Top, Right, Bottom; }

    public struct MONITORINFO {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
'@

[Fit.F]::SetProcessDPIAware() | Out-Null

. (Join-Path $PSScriptRoot 'common.ps1')

$WIN = 0x5B; $CTRL = 0x11; $ESC = 0x1B; $UP = 2

function Send-Chord([byte]$key) {
    [Fit.F]::keybd_event($WIN,  0, 0,   [UIntPtr]::Zero)
    [Fit.F]::keybd_event($CTRL, 0, 0,   [UIntPtr]::Zero)
    [Fit.F]::keybd_event($key,  0, 0,   [UIntPtr]::Zero)
    [Fit.F]::keybd_event($key,  0, $UP, [UIntPtr]::Zero)
    [Fit.F]::keybd_event($CTRL, 0, $UP, [UIntPtr]::Zero)
    [Fit.F]::keybd_event($WIN,  0, $UP, [UIntPtr]::Zero)
}

function Get-PaletteRect([uint32[]]$pids) {
    $best = $null

    $cb = [Fit.F+EnumProc]{
        param($h, $p)

        if (-not [Fit.F]::IsWindowVisible($h)) { return $true }

        $owner = [uint32]0
        [Fit.F]::GetWindowThreadProcessId($h, [ref]$owner) | Out-Null
        if ($pids -notcontains $owner) { return $true }

        $r = New-Object Fit.F+RECT
        if (-not [Fit.F]::GetWindowRect($h, [ref]$r)) { return $true }
        if (($r.Bottom - $r.Top) -lt 100 -or ($r.Right - $r.Left) -lt 100) { return $true }

        $script:best = $r
        return $false
    }

    [Fit.F]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
    return $script:best
}

$screens = [System.Windows.Forms.Screen]::AllScreens

Write-Host "monitors:"
for ($i = 0; $i -lt $screens.Count; $i++) {
    '  {0}. {1} primary={2} {3}' -f ($i + 1), $screens[$i].DeviceName, $screens[$i].Primary, $screens[$i].Bounds
}
Write-Host ""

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
$proc = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 4

try {
    # The palette centres on the monitor holding the FOREGROUND WINDOW, not the pointer, so
    # picking a monitor means putting a window there and focusing it. charmap is small,
    # harmless and starts instantly.
    if ($Monitor -ge 1 -and $Monitor -le $screens.Count) {
        $b = $screens[$Monitor - 1].WorkingArea
        $scratch = Start-Process (Join-Path $env:SystemRoot 'System32\charmap.exe') -PassThru
        Start-Sleep -Seconds 2

        [Fit.F]::SetWindowPos($scratch.MainWindowHandle, [IntPtr]::Zero,
            ($b.Left + 80), ($b.Top + 80), 0, 0, 0x0001 -bor 0x0004) | Out-Null
        Start-Sleep -Milliseconds 300

        [Fit.F]::SetForegroundWindow($scratch.MainWindowHandle) | Out-Null
        Start-Sleep -Milliseconds 600
    }

    $cfg = Get-RoostConfig
    Send-Chord (Get-ChordKey $cfg.MoveWindowHotkey)
    Start-Sleep -Seconds 3

    $r = Get-PaletteRect @([uint32]$proc.Id)

    if (-not $r) { throw "the palette did not appear" }

    $w = $r.Right - $r.Left
    $h = $r.Bottom - $r.Top

    $mon = [Fit.F]::MonitorFromWindow((Get-Process -Id $proc.Id).MainWindowHandle, 2)
    $mi = New-Object Fit.F+MONITORINFO
    $mi.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf($mi)

    # MainWindowHandle is unreliable for a WPF tray app, so resolve the monitor from the
    # rectangle we actually found.
    $mid = New-Object System.Drawing.Point(($r.Left + [int]($w / 2))), (($r.Top + [int]($h / 2)))
    $screen = [System.Windows.Forms.Screen]::FromPoint($mid)
    $work = $screen.WorkingArea

    $overflow = $r.Bottom - ($work.Top + $work.Height)

    Write-Host ""
    Write-Host ("palette   x={0} y={1}  {2}x{3}  bottom={4}" -f $r.Left, $r.Top, $w, $h, $r.Bottom)
    Write-Host ("monitor   {0}  work {1}" -f $screen.DeviceName, $work)

    if ($overflow -gt 0) {
        Write-Host ("RESULT    OFF THE BOTTOM by $overflow px") -ForegroundColor Red
    } else {
        Write-Host ("RESULT    fits, $(-$overflow) px clear below") -ForegroundColor Green
    }

    # One screenshot of the palette itself, scaled down: a 4K-wide capture is more pixels
    # than anything downstream will keep.
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $h))
    $g.Dispose()

    $maxW = 1200
    if ($w -gt $maxW) {
        $sw = $maxW
        $sh = [int]($h * $maxW / $w)
        $small = New-Object System.Drawing.Bitmap $sw, $sh
        $sg = [System.Drawing.Graphics]::FromImage($small)
        $sg.InterpolationMode = 'HighQualityBicubic'
        $sg.DrawImage($bmp, 0, 0, $sw, $sh)
        $sg.Dispose()
        $bmp.Dispose()
        $bmp = $small
    }

    $bmp.Save($Shot, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "screenshot $Shot"

    [Fit.F]::keybd_event($ESC, 0, 0, [UIntPtr]::Zero)
    [Fit.F]::keybd_event($ESC, 0, $UP, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 500

    if ($scratch -and -not $scratch.HasExited) { $scratch.Kill() }
}
finally {
    Get-Process Roost -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill() }
    Start-Sleep -Seconds 1
    Write-Host "restoring the elevated logon task"
    & (Join-Path $PSScriptRoot 'publish.ps1') | Out-Null
}

Write-Host ""
Write-Host "=== palette height log ==="
Get-Content (Join-Path $env:LOCALAPPDATA "Roost\logs\roost-$(Get-Date -Format yyyyMMdd).log") |
    Select-String 'palette height' | Select-Object -Last 4
