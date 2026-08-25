# Working on Roost

Windows 11 tray app, C# / .NET 9 / WPF. Read [README.md](README.md) for what it does and
[docs/NOTES.md](docs/NOTES.md) before touching virtual-desktop interop or the palette's
layout. NOTES is where the expensive discoveries live; several of them look like bugs if
you meet them cold.

## Build and run

WPF cannot be built on Linux. From a WSL session, drive the Windows toolchain:

```bash
PS=/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe   # not always on PATH

$PS -NoProfile -Command "cd C:\Users\bill\dev\roost; dotnet build src\Roost.App\Roost.App.csproj -c Release -v q --nologo"
$PS -ExecutionPolicy Bypass -File 'C:\Users\bill\dev\roost\scripts\publish.ps1'
```

`publish.ps1` kills the running instance, rebuilds `dist\Roost.exe`, and restarts the
elevated logon task. It is the only deploy step.

Quote Windows paths passed through bash, or bash strips the backslashes before the .exe
sees them.

## Testing the palette

The autostart task runs at highest privileges, and synthetic input cannot reach a
higher-integrity process. Any script that drives the palette with `keybd_event` or
`SendKeys` silently does nothing against it. Stop the task and run an unelevated instance:

```bash
$PS -NoProfile -Command "schtasks /end /tn Roost | Out-Null; Start-Sleep -Seconds 1; Get-Process Roost -EA SilentlyContinue | ForEach-Object { taskkill /PID \$_.Id /F | Out-Null }; Start-Sleep -Seconds 1; Start-Process 'C:\Users\bill\dev\roost\dist\Roost.exe'"
```

`Stop-Process` will not kill the elevated one; `schtasks /end` plus `taskkill /F` will.

**Always re-run `publish.ps1` afterwards** to put the elevated instance back, and confirm
`elevated=True` in the newest `%LOCALAPPDATA%\Roost\logs\roost-<date>.log`. Leaving Bill
with an unelevated Roost means it silently cannot move admin-owned windows.

In a harness: `SendKeys.SendWait('/')` works where `SendInput` with `KEYEVENTF_UNICODE`
does not, `SetProcessDPIAware()` must come before any `GetWindowRect` or screenshots crop
wrong, and `GetWindowTextW` needs `CharSet=CharSet.Unicode` or every title comes back as
its first letter.

The end-to-end scripts in `scripts\` take over the live desktop for a few seconds. Ask
before running them.

`spike\Roost.Spike` is the read-only diagnostic for anything desktop-related:
`--list --windows`, `--current`, `--internal` (which COM interface IDs this build accepts).

## Things that will bite

- **WinForms is enabled** for the tray icon, so `System.Drawing` is in scope everywhere and
  `Brush`, `Color`, `Pen`, `FontFamily`, `Point`, `FlowDirection` and `PixelFormat` are all
  ambiguous. Every UI file carries alias `using` directives at the top. A new one without
  them fails on CS0104.
- **The palette is a layered window** (`AllowsTransparency="True"`). Every intermediate
  layout it is measured at gets composited, so a measure-then-correct pass is a visible
  frame, not an implementation detail. Do not animate `Window.Width`/`Height`: the resize
  and the `SetWindowPos` that belongs with it land in different frames. Animate a transform
  on the content inside a window whose size does not change. NOTES has the full account.
- **Undocumented COM interfaces** back everything about desktops except moving a window.
  IIDs change between Windows builds. Probe, never hardcode a build number, and fail loudly
  at startup rather than silently per action.
- **Cloaking is not a "hidden window" filter.** Windows cloaks every window on a
  non-current desktop. Only a cloaked window on the *current* desktop is a ghost.

## House style

Match what is already there. The code carries fairly dense comments, and they explain *why*
a thing is done rather than restating what it does; a decision that took an experiment to
land is worth a paragraph. Anything that would be rediscovered expensively goes in
`docs/NOTES.md`, dated, rather than only in a commit message.
