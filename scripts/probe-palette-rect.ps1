# Passive diagnostic: waits for the palette to appear and reports where it actually landed
# against the monitor it landed on. Reads only - no synthetic input, nothing moved, so it is
# safe to leave running while you work.
#
# Open the palette however you normally would. Every distinct rectangle it settles at gets
# one line, with the monitor's work area and DPI beside it so "off the bottom" is a number
# rather than an impression.
#
#   .\probe-palette-rect.ps1 -Seconds 90

param(
    [int]$Seconds = 90
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms

Add-Type -Name P -Namespace Probe -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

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

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern int GetClassNameW(System.IntPtr h, System.Text.StringBuilder s, int n);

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

# Without this every rectangle comes back virtualised and a 150% panel reads as 100%.
[Probe.P]::SetProcessDPIAware() | Out-Null

$roost = Get-Process Roost -ErrorAction SilentlyContinue

if (-not $roost) { throw "Roost is not running." }

$pids = @($roost | ForEach-Object { [uint32]$_.Id })

Write-Host "watching Roost (pid $($pids -join ', ')) for $Seconds seconds - open the palette"
Write-Host ""

$seen  = @{}
$until = (Get-Date).AddSeconds($Seconds)

while ((Get-Date) -lt $until) {
    $windows = New-Object System.Collections.ArrayList

    $cb = [Probe.P+EnumProc]{
        param($h, $p)

        if (-not [Probe.P]::IsWindowVisible($h)) { return $true }

        $owner = [uint32]0
        [Probe.P]::GetWindowThreadProcessId($h, [ref]$owner) | Out-Null
        if ($pids -notcontains $owner) { return $true }

        $cls = New-Object System.Text.StringBuilder 256
        [Probe.P]::GetClassNameW($h, $cls, 256) | Out-Null

        $null = $windows.Add([pscustomobject]@{ H = $h; Class = $cls.ToString() })
        return $true
    }

    [Probe.P]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null

    foreach ($w in $windows) {
        $r = New-Object Probe.P+RECT
        if (-not [Probe.P]::GetWindowRect($w.H, [ref]$r)) { continue }

        $height = $r.Bottom - $r.Top
        $width  = $r.Right - $r.Left

        # The tray icon owns a 0x0 message window; only the palette has real pixels.
        if ($height -lt 100 -or $width -lt 100) { continue }

        $mon = [Probe.P]::MonitorFromWindow($w.H, 2)
        $mi  = New-Object Probe.P+MONITORINFO
        $mi.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf($mi)
        [Probe.P]::GetMonitorInfoW($mon, [ref]$mi) | Out-Null

        $dx = [uint32]0; $dy = [uint32]0
        [Probe.P]::GetDpiForMonitor($mon, 0, [ref]$dx, [ref]$dy) | Out-Null

        $key = "$($w.Class)|$($r.Left),$($r.Top),$width,$height"
        if ($seen.ContainsKey($key)) { continue }
        $seen[$key] = $true

        $workTop    = $mi.rcWork.Top
        $workBottom = $mi.rcWork.Bottom
        $overflow   = $r.Bottom - $workBottom

        Write-Host ("palette  x={0} y={1}  {2}x{3}" -f $r.Left, $r.Top, $width, $height)
        Write-Host ("  monitor work area  y {0}..{1}  ({2} tall)  dpi {3} = {4}%" -f `
            $workTop, $workBottom, ($workBottom - $workTop), $dy, [int]($dy / 96 * 100))
        Write-Host ("  palette bottom     {0}" -f $r.Bottom)

        if ($overflow -gt 0) {
            Write-Host ("  OFF THE BOTTOM by {0} px" -f $overflow) -ForegroundColor Red
        } else {
            Write-Host ("  fits, {0} px to spare" -f (-$overflow)) -ForegroundColor Green
        }

        Write-Host ""
    }

    Start-Sleep -Milliseconds 150
}

Write-Host "done watching"
