# Roost

A resident Windows 11 tray utility that moves the active window to another virtual
desktop from a type-to-search palette, and creates + names new desktops on the fly.

## Requirements

- Windows 11. Built and tested on 25H2 (build 26200); the 22H2/23H2 interface generation
  is not currently in the candidate list, so older builds may need one added.
- .NET 9 SDK, on Windows, to build. WPF cannot be built on Linux.
- Nothing to install to run: the published exe is self-contained.

## A caveat worth reading first

Windows exposes **no supported API** for enumerating, creating, naming, switching or
reordering virtual desktops. Only moving a window has a documented call, and that one
refuses to touch windows owned by other processes, which is every window this tool exists
to move.

So the interesting half of this runs on undocumented COM interfaces whose identifiers
change between Windows builds. That is a deliberate, understood dependency, not an
oversight: it is the only way the feature exists at all. The design confines it, probes for
interfaces instead of hardcoding build numbers, keeps a keystroke fallback wherever Windows
provides one, and fails loudly at startup rather than silently mid-action. See
[docs/NOTES.md](docs/NOTES.md) for the full stability analysis, the traps found along the
way, and what to do when an update breaks something.

## Why this exists

Splitting a pile of unrelated windows on Desktop 1 into per-project desktops currently
means Win+Tab, horizontal scrolling through 14 desktops, creating a desktop at the far
right, renaming it, dragging it left, then dragging windows onto it. This replaces all
of that with: hotkey, type part of a desktop name, Enter.

## Layout

```
src/Roost.Interop/  Virtual-desktop access layer. Registry reads + COM interop,
                    stratified by stability (see docs/NOTES.md). No UI.
src/Roost.App/      WPF tray app: hotkey/mouse hooks, palette window, config, logging.
spike/Roost.Spike/  Console harness for probing COM interfaces and verifying which
                    operations actually work on a given Windows build. Kept in the
                    repo permanently: it is the diagnostic to run after a Windows
                    update breaks something.
scripts/            Build, publish, and autostart-task install/uninstall.
docs/NOTES.md       Findings, registry paths, build-specific IIDs, open questions.
```

## Build

Requires the .NET 9 SDK on **Windows** (not WSL). WPF cannot be built on Linux, and
the shipped .exe must live on the Windows filesystem because it autostarts at logon.

```powershell
cd C:\dev\roost
dotnet build
dotnet run --project spike\Roost.Spike      # capability report for this machine
```

Release, single self-contained .exe:

```powershell
.\scripts\publish.ps1
```

## Target environment

Recorded from the dev machine, 2026-08-05:

| | |
|---|---|
| Windows | 11 25H2, build 26200.8875 |
| Desktops in use | ~20 |
| Keyboard layout | Dvorak (this drives the default hotkey letters) |
| Displays | laptop + 1 external (virtual desktops switch both together) |
| Also running | PowerToys FancyZones (orthogonal; moving a window between desktops preserves its zone) |

The test scripts derive the desktop names they use at runtime, so they are not tied to this
layout and will run anywhere with at least two desktops.

## License

MIT. See [LICENSE](LICENSE).

## Install

```powershell
.\scripts\publish.ps1     # builds dist\Roost.exe (single file, ~71 MB)
```

Then set up autostart. Easiest is the `.cmd` wrapper, which self-elevates and bypasses
the execution policy for its own process only:

```
scripts\install-autostart.cmd     (approve the UAC prompt)
```

Both of those are needed and neither is obvious. Registering a highest-privileges
scheduled task requires admin, and Windows' default execution policy refuses to run a
`.ps1` from disk at all, so calling the PowerShell script directly fails with
`running scripts is disabled on this system` even from an elevated prompt. To do it by
hand instead:

```powershell
# in an ELEVATED PowerShell
Set-ExecutionPolicy -Scope Process Bypass -Force
.\scripts\install-autostart.ps1
```

The task runs at highest privileges. That *may* matter for moving windows owned by
elevated processes, though see the elevation note in docs/NOTES.md: the requirement is
assumed, not verified. It costs nothing either way.

`scripts\uninstall-autostart.cmd` removes the task and stops the process.

## Usage

**Win + `** (the key above Tab) is the only hotkey you need, and the only one bound by
default. It opens the palette, and every desktop operation is reachable from there, including
just switching with no move (`Enter`). `SwitchDesktopHotkey` can optionally be set to open the
same palette without the move-related keys, since there is no captured window to move in that
case; it's a leaner view, not a different action.

Two keys, both under the left hand, and the backtick key sits in the same place on every
keyboard layout. It was chosen after probing the alternatives: Windows keeps Win+A, Win+Q,
Win+S, Win+Z and Win+Tab for itself and refuses to hand them over. Letter chords follow the
active layout (the earlier default, Win+Ctrl+H, was picked for a Dvorak right hand and still
works if set in the config).

The desktop you are currently on is named in its own panel above the list, in a size meant
to be glanced at rather than read. With two dozen desktops that is the question asked most
often and it should never need looking for.

The list below shows every desktop and then every open window, growing to whatever the
monitor can display before it has to scroll. The number on the right of a desktop row is
the window count on that desktop; zero marks a candidate for deleting.

Every key is printed along the bottom of the palette, so nothing has to be looked up:

| Key | What it does |
|---|---|
| type | Search desktops, window titles and application names all at once |
| `↑` `↓` | Move the selection. PageUp/PageDown jump further |
| `Enter` | Desktop row: go there, moving nothing. Window row: go focus that window. A single click does the same |
| `Ctrl+Enter` | Move app there and stay. A window row stands for the desktop it is on |
| `Alt+Enter` | Move app there and follow it. Same on a window row |
| `F2` | Rename the selected desktop. The search box becomes the edit field, pre-filled |
| `Ctrl+↑` `Ctrl+↓` | Move the desktop one position earlier or later, updating live |
| `Delete` | Delete the selected desktop, after asking where its windows should go |
| `F3` | Sort this desktop: walk the windows on the desktop you are on and send each where it belongs |
| `F4` | Show it: bring the highlighted window up behind the palette, and take its picture |
| `Esc` | Back one step, or cancel from the list and hand focus back |

Deleting never closes windows. It asks which desktop they should move to, defaulting to the
first one, and that list filters like any other. That question is the confirmation, so there
is no second one.

`Delete` is also the search box's forward-delete key. It acts on the highlighted desktop
whenever the box has nothing selected and nothing to the right of the caret — which is where
the caret sits after you type a filter — and edits the text otherwise.

The palette stays open after a rename, reorder or delete so several can be done in one visit.

Typing a name that matches no existing desktop offers to create it. Enter creates it and
switches to it, moving nothing; Ctrl+Enter creates it and parks your window there;
Alt+Enter creates it, moves your window onto it, and follows — the whole "split this
project out" flow in one gesture.

An empty search box lists recently used destinations first, then every open window.

### Finding a window

Windows are in the same list as desktops, so there is no mode to enter: open Roost and
start typing. Enter or a single click on a window row switches to that desktop and focuses
that exact window; it never moves the window that was active when Roost opened.

Search terms are separated by spaces, and each one can land on a desktop name, a window
title or an application name, in any order. So `obs ammi` and `ammi obs` both find the
Obsidian window called Ammi, and `comm slack` finds the Slack window sitting on the Comm
desktop. A term that matches a desktop's name also surfaces every window on that desktop,
ranked below anything that matched by title. Results update on every keystroke and every
matched run is emphasised in place, in both the title and the application name.

Each row is the window's title, with the application's own name trimmed off the end: the
list reads "Quarterly plan" rather than "Quarterly plan - Google Chrome" thirty times over.
That trimming is general rather than a list of known apps. It splits at the last separator,
strips a version number or parenthetical off what follows, and removes it only if what is
left really is that window's application, so `- Google Chrome` and `- Obsidian 1.13.7` both
go without a real part of a title being eaten.

Supporting the title, small and deliberately not competing with it: the application's icon,
a narrow colour band keyed to the application so a run of windows from one app can be
scanned down the left edge, and the application's name underneath. Terminal windows get a
drawn shell icon rather than the host's own, because "Windows Terminal" is the least
interesting thing about a terminal window. Rows sitting on the desktop you are already on
get a filled pill instead of plain text for the desktop name, so "is this one here?" is
answerable without reading anything.

Beside the list is a live picture of the highlighted window, which is the only practical way
to tell three identically titled browser windows apart. It works for minimized windows and
for windows parked on other desktops. Some applications decline to render one, in which case
the panel says so. Its width comes from the monitor: a wide display gets a large preview, a
laptop panel gets a smaller one, and a display with no room for a useful one does not get a
preview at all rather than one hanging off the right-hand edge. `ShowWindowPreview` in the
config turns it off entirely.

Window search covers the titled top-level windows Windows exposes in its Alt-Tab-style
window list, including minimized windows and windows on other virtual desktops. For a web
browser the title is the active tab's; the other tabs are listed under the picture instead
(see below).

Highlight a desktop row and the same panel shows a mosaic of up to six of the windows on it,
so "what is on Med?" is answered without going there. The same mosaic appears while choosing
where a deleted desktop's windows should go.

### Sorting a pile of windows

`F3` from the palette turns the list into a queue of the windows on the desktop you are
standing on. That is the desktop everything lands on after a Windows restart, and it is the
job this mode exists for. Each window shows where Roost thinks it belongs and why, in small
type next to it:

- **blue**, e.g. `→ Med · last seen there` or `was there before the restart`: Roost's own
  record has seen this exact window (same app, same title) on that desktop and nowhere else;
- **italic with a question mark**, e.g. `→ Angles UX? · or Comm · 6 looked like this`: it has
  lived in more than one place, and the one shown is where a window of that size and position
  sat before;
- **grey `stays here`**: it has only ever lived on this desktop.

`Enter` sends the highlighted window to its suggestion and the next one lights up, so a pile of
sixty is a run of Enters with a glance at each. A window with no suggestion asks where, with the
usual filterable list and a create row. `Ctrl+Enter` asks even when there is a suggestion.
`↓` leaves a window where it is. `Ctrl+Space` marks a window (a bare Space does too when the
search box is empty), `Ctrl+A` marks everything shown, and `Enter` then sends the marked set in
one go, asking once for a destination unless they all share a suggestion. Typing filters the
queue, so `obsidian`, `Ctrl+A`, `Enter`, `obs`, `Enter` sends every Obsidian window to the
Obsidian desktop. `Delete` closes the highlighted (or marked) windows, the other half of
triage: the app gets the same close request its own button sends, so anything with unsaved
work asks first. The palette stays open throughout and counts what has been sent in the
header. `SortShowGrid` in the config swaps the preview for a grid of every window on the
desktop as pictures; it was tried and set aside, and is kept in case it earns its place.

Nothing is ever moved without a keystroke. Roost never sorts on its own, because Chrome puts
its own windows back on their desktops after a restart and two systems disagreeing about the
same window would be worse than one pile.

### Pictures of minimized windows

Windows has no picture of a minimized window and will not give one to anyone: Task View gets
its thumbnails through private interfaces. So Roost takes its own. Every window is photographed
when you leave it (switch away, minimize it), plus a slow background pass for windows never
focused, and that picture is what the palette shows once the window is minimized, captioned
with how old it is. A window Roost has never seen open says so, and `F4` brings it up behind
the palette and takes the picture then, without taking the typing focus. For a minimized window
on another desktop `F4` does this invisibly. Pictures live in `%LOCALAPPDATA%\Roost\pictures`,
the record of where windows were in `%APPDATA%\Roost\windows.json`; `RememberWindows` in the
config turns both off.

### Browser tabs

A Chrome or Edge window's title and picture only show the tab in front. Roost asks the browser
for the rest through Windows' UI Automation interface and lists them under the picture, the
front one in bold, with the tab count on the row. That works for windows on other desktops and
for minimized ones. The asking switches the browser into its accessibility mode until about
30 seconds after the asking stops, so Roost only asks about windows it is showing. If the
browser ever feels slower while the palette is open, `ShowBrowserTabs` in the config is the
switch.

### After a restart

A few minutes after you sign in following a restart, once the apps have reopened, a tray notice
says how many windows on the current desktop probably belong on other desktops, and clicking it
opens sort mode with those at the top. It is a notice, not an action: see above. `RestartNotice`
turns it off.

Right-click the tray icon for the hotkey list, the config file, and the log folder.

Defaults live in `%APPDATA%\Roost\config.json` and are re-read by "Reload config" in the
tray menu. Run `scripts\probe-hotkeys.ps1` before choosing a different hotkey: Windows holds
more chords than it admits to (`Win+Ctrl+M` is Magnifier settings, `Win+A` is Quick Settings).

There is also a "send the active window to the last desktop you created" action. It is
implemented but left unbound, because typing two or three characters into the palette
turned out to be quick enough. Set `SendToLastCreatedHotkey` in the config to enable it.

## Operations

**Rebuilding after a code change.** `scripts\publish.ps1` stops any running instance
first (a live process holds `dist\Roost.exe` open and the publish would fail partway), and
restarts the logon task afterwards if one is registered. So a rebuild is just:

```powershell
.\scripts\publish.ps1
```

Note the logon task points at `C:\dev\roost\dist\Roost.exe`. Moving or
deleting the repo breaks autostart; re-run `install-autostart.ps1` after relocating it.

**If Windows loses your desktop names.** An Explorer crash or a major Windows update can
wipe the names in HKCU, leaving a row of "Desktop 7". The app snapshots GUID-to-name into
`%APPDATA%\Roost\state.json` on every create and every palette open, so:

```powershell
dotnet run --project spike\Roost.Spike -- --restore-names          # shows what it would do
dotnet run --project spike\Roost.Spike -- --restore-names --apply  # writes them back
```

It only touches desktops that still exist, so deleted ones are never resurrected.

**If a Windows update breaks it.** The undocumented interface IDs change between builds.
The app checks at startup and, if the check fails, shows a tray balloon and disables
moving windows rather than failing silently per action. To diagnose:

```powershell
dotnet run --project spike\Roost.Spike -- --internal
```

That reports which interface IDs this build accepts. Add the new one to the candidate
list in `src\Roost.Interop\Com.cs` and check the vtable layout in `ComInternal.cs` against
a maintained reference. There is no fallback for moving windows: Windows ships no hotkey
for it, so that capability is the one thing an update can genuinely take away.

**Other useful spike modes.** All read-only except `--delete`.

```powershell
dotnet run --project spike\Roost.Spike -- --list             # desktops with window counts
dotnet run --project spike\Roost.Spike -- --list --windows   # ...and the window titles
dotnet run --project spike\Roost.Spike -- --current          # which desktop am I on
dotnet run --project spike\Roost.Spike -- --switch Comm      # switch, bypassing the app
dotnet run --project spike\Roost.Spike -- --delete "Name"    # remove a stray desktop
```

`--list` is the one to reach for if the window counts in the palette ever look wrong; it
computes them the same way and can print the titles behind each number.

**Test scripts.** Each drives the real published exe with synthetic keystrokes and asserts
against the registry, then puts the machine back as it found it.

```powershell
.\scripts\smoke-test.ps1 -Commit -TestCreate   # move, follow, create-name-position-move
.\scripts\switch-bug.ps1                       # switching sticks, Win32 and UWP focused
.\scripts\manage-desktops.ps1                  # create, rename, reorder, delete
.\scripts\probe-hotkeys.ps1                    # which chords are free on this machine
.\scripts\sort-mode.ps1                        # sort mode end to end: F3, filter, picker, marks, Delete, arrival pictures
```

**Logs** are in `%LOCALAPPDATA%\Roost\logs`, one file per day, pruned after 14 days.
Every failed operation records its HRESULT there.

## Status

Working end to end on Windows 11 25H2 (26200.8875), verified by the test scripts above:

- move the active window to an existing desktop, and follow it there
- create a desktop, name it, insert it after the current one, move the window onto it
- switch desktops with no move, and have it stick
- rename, reorder and delete desktops from the palette
- window counts per desktop
- find a window by title or application across every desktop, with a live preview of it
- sort a desktop's windows onto other desktops in a run of Enters, with suggestions from a
  record of where each window was last seen, marking for batch moves, and a picture grid
- pictures of minimized windows, taken while they were still open
- a browser window's tabs listed under its picture, with the count on the row
- a peek at any desktop's windows from its row, and while choosing where deleted ones go
- a tray notice after a restart with a click into sort mode
- palette sizes itself to the monitor it opens on and does not resize while it is up
- in-app help, and a config file that documents itself
- errors surface as tray balloons and always land in the log

Not yet built: mouse-button binding, searching browser tabs by title. See the deferred list in
docs/NOTES.md.
