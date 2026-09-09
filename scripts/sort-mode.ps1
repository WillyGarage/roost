# End-to-end test of "Sort this desktop" (F3) and the picture-on-arrival hook, driving the
# real published exe with synthetic keystrokes and reading the palette back through UI
# Automation. Takes over the screen for about two minutes. Everything it moves or closes is
# a scratch window it opened itself, and it deletes the scratch desktop it creates.
#
# Needs an UNELEVATED Roost (synthetic input cannot reach the elevated logon-task instance),
# so it stops that one first and restarts the task at the end.
#
#   .\sort-mode.ps1

param([string]$Scratch = 'Zz Roost Test')

. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$ErrorActionPreference = 'Stop'

$root   = Split-Path -Parent $PSScriptRoot
$exe    = Join-Path $root 'dist\Roost.exe'
$log    = Join-Path $env:LOCALAPPDATA "Roost\logs\roost-$(Get-Date -Format yyyyMMdd).log"
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$spike  = Join-Path $root 'spike\Roost.Spike'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

Add-Type -Name K -Namespace Sort -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool BringWindowToTop(System.IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr hWnd, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern System.IntPtr FindWindowW(string cls, string title);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindow(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumProc(System.IntPtr h, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, System.IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowTextW(System.IntPtr h, System.Text.StringBuilder s, int n);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassNameW(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
[Sort.K]::SetProcessDPIAware() | Out-Null

$WIN = 0x5B; $CTRL = 0x11; $RET = 0x0D; $UP = 2; $F3 = 0x72; $F4 = 0x73; $DEL = 0x2E; $ESC = 0x1B; $SPACE = 0x20; $BKSP = 0x08

function Send-Key([byte]$vk) { [Sort.K]::keybd_event($vk,0,0,[UIntPtr]::Zero); [Sort.K]::keybd_event($vk,0,$UP,[UIntPtr]::Zero); Start-Sleep -Milliseconds 45 }
function Send-CtrlKey([byte]$vk) { [Sort.K]::keybd_event($CTRL,0,0,[UIntPtr]::Zero); [Sort.K]::keybd_event($vk,0,0,[UIntPtr]::Zero); [Sort.K]::keybd_event($vk,0,$UP,[UIntPtr]::Zero); [Sort.K]::keybd_event($CTRL,0,$UP,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60 }
function Send-WinKey([byte]$vk) { [Sort.K]::keybd_event($WIN,0,0,[UIntPtr]::Zero); [Sort.K]::keybd_event($vk,0,0,[UIntPtr]::Zero); [Sort.K]::keybd_event($vk,0,$UP,[UIntPtr]::Zero); [Sort.K]::keybd_event($WIN,0,$UP,[UIntPtr]::Zero) }
function Send-Text([string]$t) { foreach ($c in $t.ToCharArray()) { if ($c -eq ' ') { Send-Key $SPACE } elseif ($c -match '[A-Za-z0-9]') { Send-Key ([byte][char]([string]$c).ToUpper()) } } }
function Clear-Box([int]$n) { for ($i=0; $i -lt $n; $i++) { Send-Key $BKSP } }

function Get-HotkeyVk([string]$chord) {
    $key = $chord.Split('+')[-1].Trim().ToLower()
    if ($key -in @('backtick','oem3','tilde')) { return [byte]0xC0 }
    return Get-ChordKey $chord
}

function Ensure-Foreground([IntPtr]$hwnd) {
    for ($i = 0; $i -lt 10; $i++) {
        if ([Sort.K]::GetForegroundWindow() -eq $hwnd) { return $true }
        [Sort.K]::ShowWindow($hwnd, 9) | Out-Null
        $fg = [Sort.K]::GetForegroundWindow(); $fgPid = [uint32]0
        $fgThread = [Sort.K]::GetWindowThreadProcessId($fg, [ref]$fgPid); $me = [Sort.K]::GetCurrentThreadId()
        $att = $false; if ($fgThread -ne 0 -and $fgThread -ne $me) { $att = [Sort.K]::AttachThreadInput($me, $fgThread, $true) }
        [Sort.K]::BringWindowToTop($hwnd) | Out-Null; [Sort.K]::SetForegroundWindow($hwnd) | Out-Null
        if ($att) { [Sort.K]::AttachThreadInput($me, $fgThread, $false) | Out-Null }
        Start-Sleep -Milliseconds 200
        if ([Sort.K]::GetForegroundWindow() -eq $hwnd) { return $true }
    }
    return $false
}

function Find-WindowByTitle([string]$fragment, [int]$waitSeconds = 6) {
    # Polls: a freshly started app takes a moment to show its window. The result lives in
    # script scope because the EnumWindows callback runs in its own scope.
    $deadline = (Get-Date).AddSeconds($waitSeconds)
    do {
        $script:found = [IntPtr]::Zero
        [Sort.K]::EnumWindows({ param($h, $l)
            if (-not [Sort.K]::IsWindowVisible($h)) { return $true }
            $sb = New-Object System.Text.StringBuilder 512; [Sort.K]::GetWindowTextW($h, $sb, 512) | Out-Null
            if ($sb.ToString() -like "*$fragment*") { $script:found = $h; return $false }
            return $true }, [IntPtr]::Zero) | Out-Null
        if ($script:found -ne [IntPtr]::Zero) { return $script:found }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    return [IntPtr]::Zero
}

# The palette is a WPF window titled "Roost" (class HwndWrapper[Roost;;...]). FindWindow from
# PowerShell does not find it (a null class marshals as an empty string), so look for it by
# class among the visible top-level windows instead.
# A scratch window is a message box shown by wscript: a plain top-level dialog with a title
# nothing else has, no console (Windows Terminal hosts every console and was putting the
# second one on the scratch desktop and switching to it), one process per window, killed by
# killing the process. Notepad is single-instance and handed the test the user's own window.
function New-ScratchWindow([string]$title) {
    $vbs = Join-Path $env:TEMP "$title.vbs"
    Set-Content -Path $vbs -Value "MsgBox ""Roost test window"", 0, ""$title""" -Encoding ASCII
    return Start-Process wscript.exe -ArgumentList @('//nologo', "`"$vbs`"") -PassThru
}

function Get-Palette {
    $script:paletteFound = [IntPtr]::Zero
    [Sort.K]::EnumWindows({ param($h, $l)
        if (-not [Sort.K]::IsWindowVisible($h)) { return $true }
        $c = New-Object System.Text.StringBuilder 256; [Sort.K]::GetClassNameW($h, $c, 256) | Out-Null
        if ($c.ToString() -like 'HwndWrapper`[Roost;*') { $script:paletteFound = $h; return $false }
        return $true }, [IntPtr]::Zero) | Out-Null
    return $script:paletteFound
}

# Reads every piece of text the palette shows, through UI Automation (WPF exposes it).
function Read-Palette {
    $h = Get-Palette
    if ($h -eq [IntPtr]::Zero) { return @() }
    $root = [Windows.Automation.AutomationElement]::FromHandle($h)
    $cond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    $texts = @()
    foreach ($t in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $cond)) { $texts += $t.Current.Name }
    return $texts
}

function Palette-State {
    $h = Get-Palette
    if ($h -eq [IntPtr]::Zero) { return "(no palette)" }
    $paletteRoot = [Windows.Automation.AutomationElement]::FromHandle($h)
    $edit = $paletteRoot.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
    $val = ''; if ($edit -ne $null) { $vp = $null; if ($edit.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) { $val = $vp.Current.Value } }
    $texts = Read-Palette
    return "box='$val' desktop='$(Get-RoostCurrentDesktopName $root)' texts: " + ($texts -join ' | ')
}

function Set-Current([string]$name) { & $dotnet run --project $spike --no-build -- --switch $name | Out-Null; Start-Sleep -Milliseconds 900 }
function Open-Palette { Send-WinKey $script:hotkey; Start-Sleep -Milliseconds 1500 }

$script:pass = 0; $script:fail = 0
function Check([string]$label, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host "PASS  $label" -ForegroundColor Green }
    else     { $script:fail++; Write-Host "FAIL  $label  $detail" -ForegroundColor Red }
}

# -----------------------------------------------------------------------------
# setup: stop the elevated instance, start a plain one
# -----------------------------------------------------------------------------

schtasks /end /tn Roost 2>$null | Out-Null
Start-Sleep -Seconds 1
# taskkill because Stop-Process cannot reach the elevated instance; its stderr must not be
# fatal under $ErrorActionPreference = 'Stop' (the process is usually already gone).
Get-Process -Name Roost -ErrorAction SilentlyContinue | ForEach-Object {
    try { & cmd /c "taskkill /PID $($_.Id) /F >nul 2>&1" } catch {}
}
Start-Sleep -Seconds 1

$logStart = if (Test-Path $log) { (Get-Content $log).Count } else { 0 }

Write-Host "starting unelevated Roost"
$roost = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 4
if ($roost.HasExited) { throw "Roost exited immediately with code $($roost.ExitCode)" }

$cfg = Get-RoostConfig
$script:hotkey = Get-HotkeyVk $cfg.MoveWindowHotkey
$homeName = Get-RoostCurrentDesktopName $root
Write-Host "hotkey : $($cfg.MoveWindowHotkey)   home : '$homeName'"

$scratchProcs = @()

try {
    # -------------------------------------------------------------------------
    # 1. create the scratch desktop from the palette, come back home
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 1. create scratch desktop ========"

    # Scratch windows are console windows with titles nothing else on the machine has, so
    # every filter below can be checked to have narrowed the queue to exactly one of ours
    # before any key that moves or closes is pressed. (An earlier version used Notepad, which
    # on Windows 11 is single-instance and handed the test the user's own window.)
    $one = New-ScratchWindow 'ROOSTSCRATCHONE'; $scratchProcs += $one
    Start-Sleep -Seconds 2
    $oneHwnd = Find-WindowByTitle 'ROOSTSCRATCHONE'
    Check "scratch window one opened" ($oneHwnd -ne [IntPtr]::Zero)
    Ensure-Foreground $oneHwnd | Out-Null

    Open-Palette
    Check "palette opened" ((Get-Palette) -ne [IntPtr]::Zero)
    Send-Text $Scratch; Start-Sleep -Milliseconds 600
    $texts = Read-Palette
    Check "typing an unknown name offers to create it" (($texts | Where-Object { $_ -like "Create desktop*$Scratch*" }).Count -gt 0)
    Send-Key $RET; Start-Sleep -Seconds 2
    Check "Enter created '$Scratch' and switched to it" ((Get-RoostCurrentDesktopName $root) -eq $Scratch)

    Set-Current $homeName
    Check "back on '$homeName'" ((Get-RoostCurrentDesktopName $root) -eq $homeName)

    function Queue-Is([string[]]$titles) {
        # The window rows currently listed: every text that is one of our scratch titles.
        $shown = @(Read-Palette | Where-Object { $_ -like 'ROOSTSCRATCH*' })
        return (($shown | Sort-Object) -join ',') -eq (($titles | Sort-Object) -join ',')
    }

    # -------------------------------------------------------------------------
    # 2. sort mode: filter, Enter -> picker, type destination, Enter
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 2. F3, filter to a window, send it via the picker ========"

    Ensure-Foreground $oneHwnd | Out-Null
    Open-Palette
    Send-Key $F3; Start-Sleep -Milliseconds 1200
    $texts = Read-Palette
    Check "F3 shows the sort header for '$homeName'" (($texts | Where-Object { $_ -like "Sort $homeName*" }).Count -gt 0) (Palette-State)

    Send-Text 'ROOSTSCRATCHONE'; Start-Sleep -Milliseconds 700
    $narrowed = Queue-Is @('ROOSTSCRATCHONE')
    Check "typing narrows the queue to exactly scratch one" $narrowed (Palette-State)

    if ($narrowed) {
        $logMark = (Get-Content $log).Count
        Send-Key $RET; Start-Sleep -Milliseconds 900
        $texts = Read-Palette
        Check "Enter with no suggestion opens the picker" (($texts | Where-Object { $_ -like 'Send*to:' }).Count -gt 0) (Palette-State)

        Send-Text 'Zz Roost'; Start-Sleep -Milliseconds 600
        Send-Key $RET; Start-Sleep -Seconds 2

        $texts = Read-Palette
        Check "back in the sort queue, header shows 1 sent" (($texts | Where-Object { $_ -like "Sort $homeName*1 sent*" }).Count -gt 0) (Palette-State)
        $moved = (Get-Content $log | Select-Object -Skip $logMark) -match 'moved "ROOSTSCRATCHONE'
        Check "log records the move of scratch one" ($moved.Count -gt 0)
        $map = Get-RoostWindowMap $root
        Check "scratch one is now on '$Scratch'" (@($map[$Scratch]) -contains 'ROOSTSCRATCHONE')
        Check "still standing on '$homeName'" ((Get-RoostCurrentDesktopName $root) -eq $homeName)
    } else {
        Write-Host "      skipping the send: refusing to press Enter on an unverified queue"
    }

    # -------------------------------------------------------------------------
    # 3. sort mode: mark a window, type a destination, Enter sends the marked one
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 3. mark, then type a desktop and Enter ========"

    Send-Key $ESC; Start-Sleep -Milliseconds 400
    Send-Key $ESC; Start-Sleep -Milliseconds 900
    Check "palette closed before opening the second scratch window" ((Get-Palette) -eq [IntPtr]::Zero)
    Check "closing the palette left us on '$homeName' (captured window was sent away)" ((Get-RoostCurrentDesktopName $root) -eq $homeName)

    $two = New-ScratchWindow 'ROOSTSCRATCHTWO'; $scratchProcs += $two
    Start-Sleep -Seconds 2
    $twoHwnd = Find-WindowByTitle 'ROOSTSCRATCHTWO'
    Check "scratch window two opened" ($twoHwnd -ne [IntPtr]::Zero)
    Ensure-Foreground $twoHwnd | Out-Null
    Check "still on '$homeName' after opening it" ((Get-RoostCurrentDesktopName $root) -eq $homeName)

    Open-Palette
    Send-Key $F3; Start-Sleep -Milliseconds 1200
    Send-Text 'ROOSTSCRATCHTWO'; Start-Sleep -Milliseconds 700
    $narrowed = Queue-Is @('ROOSTSCRATCHTWO')
    Check "queue narrowed to exactly scratch two" $narrowed (Palette-State)

    if ($narrowed) {
        Send-CtrlKey $SPACE; Start-Sleep -Milliseconds 400
        $texts = Read-Palette
        Check "Ctrl+Space marked it (header shows 1 marked)" (($texts | Where-Object { $_ -like 'Sort*1 marked*' }).Count -gt 0) (Palette-State)

        Clear-Box 20
        Send-Text 'zz roost'; Start-Sleep -Milliseconds 800
        $texts = Read-Palette
        Check "typing a desktop name echoes Enter -> $Scratch" (($texts | Where-Object { $_ -like "Enter*$Scratch" }).Count -gt 0) (Palette-State)

        $logMark = (Get-Content $log).Count
        Send-Key $RET; Start-Sleep -Seconds 2
        $moved = (Get-Content $log | Select-Object -Skip $logMark) -match 'moved "ROOSTSCRATCHTWO'
        Check "log records the move of scratch two" ($moved.Count -gt 0)
        $map = Get-RoostWindowMap $root
        Check "scratch two is now on '$Scratch'" (@($map[$Scratch]) -contains 'ROOSTSCRATCHTWO')
        Check "still standing on '$homeName'" ((Get-RoostCurrentDesktopName $root) -eq $homeName)
    }

    # -------------------------------------------------------------------------
    # 4. F3 on a highlighted desktop sorts THAT desktop; Ctrl+A + typed name brings them back
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 4. F3 on a highlighted desktop row ========"

    Send-Key $ESC; Start-Sleep -Milliseconds 500
    Send-Text 'Zz Roost'; Start-Sleep -Milliseconds 700
    Send-Key $F3; Start-Sleep -Milliseconds 1500
    $texts = Read-Palette
    Check "F3 on the '$Scratch' row sorts that desktop" (($texts | Where-Object { $_ -like "Sort $Scratch*" }).Count -gt 0) (Palette-State)
    $both = Queue-Is @('ROOSTSCRATCHONE','ROOSTSCRATCHTWO')
    Check "its queue is exactly our two scratch windows" $both (Palette-State)

    if ($both) {
        Send-CtrlKey 0x41; Start-Sleep -Milliseconds 500
        $texts = Read-Palette
        Check "Ctrl+A marked both (header shows 2 marked)" (($texts | Where-Object { $_ -like 'Sort*2 marked*' }).Count -gt 0) (Palette-State)
        Clear-Box 20
        Send-Text $homeName; Start-Sleep -Milliseconds 700
        $texts = Read-Palette
        Check "typing '$homeName' echoes Enter -> $homeName" (($texts | Where-Object { $_ -like "Enter*$homeName" }).Count -gt 0) (Palette-State)
        $logMark = (Get-Content $log).Count
        Send-Key $RET; Start-Sleep -Seconds 2
        $moved = (Get-Content $log | Select-Object -Skip $logMark) -match 'moved "ROOSTSCRATCH'
        Check "log records both moves back" ($moved.Count -eq 2) ("moves: " + ($moved -join ' | '))
        $map = Get-RoostWindowMap $root
        Check "both are back on '$homeName'" ((@($map[$homeName]) -contains 'ROOSTSCRATCHONE') -and (@($map[$homeName]) -contains 'ROOSTSCRATCHTWO'))
    }

    # -------------------------------------------------------------------------
    # 5. Delete closes the highlighted scratch window, and only that one
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 5. Delete closes the highlighted window ========"

    Send-Key $ESC; Start-Sleep -Milliseconds 500
    Send-Key $F3; Start-Sleep -Milliseconds 1200
    Send-Text 'ROOSTSCRATCHONE'; Start-Sleep -Milliseconds 700
    $narrowed = Queue-Is @('ROOSTSCRATCHONE')
    Check "queue narrowed to exactly scratch one" $narrowed (Palette-State)
    if ($narrowed) {
        $logMark = (Get-Content $log).Count
        Send-Key $DEL; Start-Sleep -Seconds 2
        $closed = @((Get-Content $log | Select-Object -Skip $logMark) | Where-Object { $_ -match 'closing "' })
        Check "exactly one close was logged, for scratch one" (($closed.Count -eq 1) -and ($closed[0] -like '*ROOSTSCRATCHONE*')) ("closes: " + ($closed -join ' | '))
        Check "scratch one is gone and scratch two is not" ($one.HasExited -and -not $two.HasExited)
    }

    # -------------------------------------------------------------------------
    # 5b. F4 gives the window focus for a moment and the palette comes back
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 5b. F4 show it ========"

    Clear-Box 20
    Send-Text 'ROOSTSCRATCHTWO'; Start-Sleep -Milliseconds 700
    if (Queue-Is @('ROOSTSCRATCHTWO')) {
        $logMark = (Get-Content $log).Count
        Send-Key $F4; Start-Sleep -Seconds 5
        $peek = @((Get-Content $log | Select-Object -Skip $logMark) | Where-Object { $_ -match 'F4 peek' })
        Check "F4 logged a peek with the foreground back" (($peek.Count -eq 1) -and ($peek[0] -like '*foreground back=True*')) ("log: " + ($peek -join ' | '))
        Check "palette is still open and in front after F4" ((Get-Palette) -ne [IntPtr]::Zero -and [Sort.K]::GetForegroundWindow() -eq (Get-Palette))
    } else {
        Check "queue narrowed to scratch two for F4" $false (Palette-State)
    }

    Send-Key $ESC; Start-Sleep -Milliseconds 400
    Send-Key $ESC; Start-Sleep -Milliseconds 600
    Check "Esc twice closes the palette" ((Get-Palette) -eq [IntPtr]::Zero)

    # -------------------------------------------------------------------------
    # 6. arriving on a desktop photographs its windows
    # -------------------------------------------------------------------------
    Write-Host ""; Write-Host "======== 6. arrival photographs ========"

    $before = (Get-Content $log).Count
    Set-Current $Scratch
    Start-Sleep -Seconds 3
    Set-Current $homeName
    Start-Sleep -Seconds 3
    $new = (Get-Content $log | Select-Object -Skip $before) -join "`n"
    Check "log shows 'arrived on' after switching" ($new -match 'arrived on ')
    Write-Host ($new -split "`n" | Where-Object { $_ -match 'arrived on' } | ForEach-Object { "      $_" })
}
finally {
    Write-Host ""; Write-Host "======== teardown ========"
    foreach ($p in $scratchProcs) { if (-not $p.HasExited) { try { $p.Kill() } catch {} } }
    Start-Sleep -Milliseconds 800
    Set-Current $homeName
    & $dotnet run --project $spike --no-build -- --delete $Scratch | Out-Null
    Check "scratch desktop deleted" (-not ((Get-RoostDesktopNames) -contains $Scratch))

    Get-Process -Name Roost -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill() } catch {} }
    Start-Sleep -Seconds 1
    schtasks /run /tn Roost | Out-Null
    Start-Sleep -Seconds 5
    $tail = Get-Content $log | Select-Object -Last 12
    Check "elevated Roost is back" (($tail -join "`n") -match 'elevated=True')

    $errors = (Get-Content $log | Select-Object -Skip $logStart) | Where-Object { $_ -match 'ERROR' }
    Check "no ERROR lines during the test" ($errors.Count -eq 0) ($errors -join ' | ')

    Write-Host ""
    Write-Host "$($script:pass) passed, $($script:fail) failed"
}
