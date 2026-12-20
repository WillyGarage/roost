# Engineering notes

## Target machine

- Windows 11 **25H2**, build **26200.8875** (`10.0.26200.0`), x64
- 14 virtual desktops currently defined
- Laptop display + 1 external monitor. Windows switches virtual desktops on all
  monitors together; there is no per-monitor virtual desktop. Nothing to implement.
- PowerToys FancyZones is running. Irrelevant to this tool: moving a window between
  desktops does not change its position or size, so its zone is preserved.

Build 26200 is recent. Public virtual-desktop libraries (MScholtes/VirtualDesktop,
VirtualDesktopAccessor) maintain per-build interface-ID tables and may not have an
entry for it yet. Assume we resolve IIDs ourselves.

## Core design principle

Windows exposes **no public API** for enumerating, creating, naming, switching, or
reordering virtual desktops. The functionality exists only behind undocumented COM
interfaces whose IIDs change between Windows builds. Every tool in this space
eventually breaks on a Windows update for exactly this reason.

So: stratify by stability, and keep the operations in the core workflow on the stable
tier wherever possible.

| Capability | Mechanism | Stability |
|---|---|---|
| Enumerate desktops, in display order | `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops` → `VirtualDesktopIDs` (REG_BINARY, packed 16-byte GUIDs) | Stable. No COM. |
| Desktop names | `HKCU\...\Explorer\VirtualDesktops\Desktops\{GUID}` → `Name` (REG_SZ) | Stable. No COM. |
| Which desktop is current | documented `IVirtualDesktopManager::GetWindowDesktopId(hwnd)` on the HWND we captured at hotkey time — that window is by definition on the current desktop | Stable. Documented API. |
| Read which desktop a window is on | documented `IVirtualDesktopManager::GetWindowDesktopId` — works cross-process | Stable. Documented API. |
| **Move a window to a desktop** | internal `MoveViewToDesktop` + `IApplicationViewCollection::GetViewForHwnd`. The documented `MoveWindowToDesktop` **cannot** do this (see Q1) | **Versioned. No fallback exists.** |
| Create a desktop | internal `CreateDesktop`; fallback `Win+Ctrl+D` + registry diff | Versioned, with fallback |
| Rename a desktop | internal `SetDesktopName`; fallback registry `Name` write | Versioned, with fallback |
| Switch desktop | internal `SwitchDesktop`; fallback N × `Win+Ctrl+←/→` | Versioned, with fallback |
| Reorder ("insert after current") | internal `MoveDesktop(desktop, index)` | Versioned, no fallback (cosmetic only) |
| Is a window movable at all | internal `CanViewMoveDesktops` | Versioned |

Consequences:

1. **Probe for interfaces, never look up by build number.** Acquire the service from
   `CLSID_ImmersiveShell`, then try each known candidate IID in order until
   `QueryInterface` succeeds; cache the winner. Build-number tables are precisely how
   these tools die on Patch Tuesday.
2. **Every versioned operation gets a keystroke fallback where one exists,** so a
   broken update degrades the tool instead of killing it. Note the important
   exception: **there is no fallback for moving a window.** Windows ships no hotkey
   for it, so if the internal interface breaks, the tool's core function breaks with
   it. Create, rename, switch, list and names all survive. Plan for the interface
   check to run at startup and say so loudly rather than failing silently per action.
3. Because desktops are addressed by GUID and name, never by index, reordering
   desktops cannot corrupt anything we persist.

## COM interop hazard

`[ComImport]` interface declarations for these interfaces are **vtable-order
dependent**. A missing or misordered method does not throw; it silently calls the
wrong slot, giving wrong behavior or a hard crash. Every declaration must be
transcribed carefully against known-good sources, and `Roost.Spike` exists to
smoke-test each method individually rather than discovering breakage inside the app.

## Findings

**2026-08-05 — registry tier confirmed working on 26200.8875.**
`Roost.Spike` enumerates all 13 desktops in correct display order with names, using
registry reads only. No COM, not elevated. So the palette's list, ordering, names, and
unnamed-fallback labels are all on the stable tier as designed.

**Orphaned name subkeys exist.** `Desktops\` held 14 subkeys against 13 live desktops:
a deleted desktop leaves its name entry behind. The desktop list must therefore be
driven by the `VirtualDesktopIDs` order blob, with names joined in as a lookup.
Enumerating `Desktops\` subkeys directly would show phantom desktops. `DesktopRegistry`
already does this correctly.

**`CurrentVirtualDesktop` registry hint was accurate** at the time of the run, but it
is still only a hint; the documented `GetWindowDesktopId` path remains the plan.

**2026-08-05 — a successful `SwitchDesktop` can be silently undone.**
Symptom: picking a desktop in the switch palette appeared to do nothing, even though the
log showed `SwitchDesktop` returning S_OK.

Cause: `SwitchDesktop` changes the visible desktop but leaves the previously focused
window still holding the **foreground**, even though that window now lives on the desktop
we just left. A well-behaved Win32 window sits there quietly and the switch holds. A UWP
window, hosted by `ApplicationFrameHost`, asynchronously re-activates itself a moment
later, and activating a window on another desktop makes Windows switch back to it. So the
bug only reproduced when the active window was something like Settings, and never from
Notepad or Character Map. That intermittency is what made it look like the switch call
itself was failing.

Fix: after a successful switch, `SetForegroundWindow` the frontmost window already on the
destination desktop. That moves the foreground off the stale window, so its late
re-activation becomes a foreground steal by a background app, which Windows refuses.

Two consequences worth remembering:

- The palette must still own the foreground when this runs, because Windows only honours
  `SetForegroundWindow` from the process that currently has it. So the palette hides and
  acts, then closes; it must not close first.
- Move-and-follow never showed the bug because by the time anything re-activated the
  captured window, that window was already on the destination, so the re-activation
  pulled the desktop the right way.

`scripts\switch-bug.ps1` is the regression test. It runs the same flow twice, once with a
plain Win32 window focused and once with a UWP window, because only the second one
catches this.

**2026-08-06 — "move and stay" (Ctrl+Enter) followed the window; the palette had no memory
of the previous desktop.** Two palette fixes, the first of which is the switch bug above in
reverse.

*Ctrl+Enter followed instead of staying.* `MoveViewToDesktop` does not switch, so on paper
"stay" needed no extra work. But the palette closes right after the move, and closing
restores activation to the window that was focused when it opened — the captured window,
which now lives on the destination. Activating a window on another desktop switches Windows
to it, so the close dragged the view across and "stay" became "follow". The fix is the
mirror image of the switch-bug fix: after a stay-move, while the palette still owns the
foreground, `SetForegroundWindow` a window that is *still on the source desktop*
(`DesktopService.HoldForegroundOn`), leaving the close nothing to pull us away with. It
falls back to the shell/desktop window when the source is now empty, and skips cloaked
"ghost" windows there (suspended apps that would not reliably hold the foreground). Applied
to every stay-move, onto an existing desktop or a freshly created one.

*No return-to-previous.* Switching left no trace, so reopening the palette defaulted to the
first desktop, not to where you just were. Now every action that lands on a *different*
desktop — go, move-and-follow, create-and-go — records the desktop it left as the
most-recent destination (`RecordDeparture`), floating it to the top of the empty-query
list. So "hotkey, Enter" is a return-to-previous toggle, the way Alt+Tab returns to the
last window. It reuses the existing `RecentDestinations` MRU, and the departed desktop
always outranks the destination, so Enter is never a no-op against the desktop you just
arrived on.

`scripts\stay-and-return.ps1` is the regression test: it moves a scratch window with
Ctrl+Enter and asserts the view stayed put *and* the window landed, then switches and
asserts a bare Enter returns to the previous desktop. Forcing the scratch window to the
foreground must use `AttachThreadInput`, never a keystroke nudge — the palette reads
modifier state on Enter, so an injected Alt silently corrupts the action under test (this
cost a full test run to learn). `spike --move "<title fragment | 0xHWND>" "<desktop>"` was
added alongside it as the deterministic repair tool for when a test moves the wrong window.

## Spike results — all questions closed, 2026-08-05

Run `dotnet run --project spike\Roost.Spike` for the read-only + keystroke round, and
`-- --internal` for the undocumented-interface round.

**Q1 — documented `MoveWindowToDesktop` cross-process: NO.**
Returns `E_ACCESSDENIED` (0x80070005) for a window owned by another process, verified
against a `charmap.exe` window. Reading is fine: `GetWindowDesktopId` and
`IsWindowOnCurrentVirtualDesktop` both work cross-process. So the documented API is
useful only as a *reader*, and the core move must use internal `MoveViewToDesktop`.

That was the plan's biggest hope and it is dead. The tool depends on undocumented COM
for its central operation, with no fallback. Everything else still degrades gracefully.

**Internal `MoveViewToDesktop`: YES.** `GetViewForHwnd` → `FindDesktop` →
`MoveViewToDesktop` moves another process's window correctly, verified by reading the
window's desktop back with the documented API. `CanViewMoveDesktops` returned true and
is the right pre-check for pinned or unmovable windows.

**Q2 — `MoveDesktop` reorder: YES.** A freshly created desktop was moved from position
14 to position 2, i.e. directly after the current desktop. "Insert after current" is
achievable; no far-right-then-drag needed. Indices are zero-based.

**Q3 — rename: YES, both ways.** Writing the registry `Name` value persists and reads
back. Internal `SetDesktopName` also works and is preferred, since going through the
shell keeps Task View in sync by construction (it writes the same registry value).
HSTRING note below.

**Q4 — IIDs accepted on build 26200.8875:**

| Interface | IID | Notes |
|---|---|---|
| `IVirtualDesktopManagerInternal` | `{53F5CA0B-158F-4124-900C-057158060B27}` | The 24H2 generation. Matches the vtable layout with `SwitchDesktopAndMoveForegroundView` at slot 8. |
| `IApplicationViewCollection` | `{1841C6D7-4F9D-42C0-AF41-8747538F10E5}` | Unchanged since Win10 1809. |
| `IVirtualDesktopPinnedApps` | `{4CE81583-1E4C-4632-A621-07A53543148F}` | For detecting/undoing "show on all desktops". |
| `IVirtualDesktop` | `{3F07F4BE-B107-441A-AF0F-39D82529072C}` | |
| `IApplicationView` | `{372E1D3B-38D3-42E4-A15B-8AB2B178F513}` | |
| `IObjectArray` | `{92CA9DCD-5622-4BBA-A805-5E9F541BD8C9}` | |

All four 22H2-and-earlier candidate IIDs returned `E_NOINTERFACE`, confirming the
probe-don't-guess approach was necessary. Note `{4970BA3D-FD4E-4647-BEA3-D89076EF4B9C}`
*also* QueryService'd successfully; it is not the interface we want and its layout is
unknown, so ignore it. Vtable layout cross-checked against MScholtes/VirtualDesktop
`VirtualDesktop11-24H2.cs` v1.21 (2025-08-11).

**Vtable sanity gate.** `GetCount` is slot 1 in every published version, so it is safe
to call before trusting the rest. `InternalSpike` compares it against the registry
desktop count and refuses to call another slot if they disagree. Keep that gate: it is
the cheap check that catches a wrong interface before a wrong call does damage.

**Additional wins beyond the original plan:**

- `SwitchDesktop` gives instant, animation-free switching in both directions, so the
  keystroke fallback is only ever a degraded mode.
- `CreateDesktop` creates *without* switching to it, unlike `Win+Ctrl+D`. That means
  "send this window to a new desktop and stay put" is possible, and the Ctrl-modifier
  behaviour in the spec comes free.

**HSTRING caveat.** `SetDesktopName` and `IVirtualDesktop::GetName` take/return
`HSTRING`. Built-in `UnmanagedType.HString` marshalling was removed in .NET 5, so the
parameter is declared `IntPtr` and the string is created with `WindowsCreateString` /
freed with `WindowsDeleteString` from `combase.dll`. `GetName` is simply not declared;
names come from the registry, which needs no COM.

## Hotkey availability, 2026-08-05

`Win+Ctrl+M` from the original spec **cannot be used**: Windows reserves it for
Magnifier settings, and `RegisterHotKey` returns error 1409. Also taken on this machine:
`Win+Ctrl+N/S/D/C/L/F/V/O`, `Win+Ctrl+Space`, `Win+Ctrl+Enter`, `Win+Alt+M`,
`Win+Alt+K`, `Win+Alt+Space`, `Win+Shift+M`, `Ctrl+Alt+K`.

Free in the `Win+Ctrl` family: `H T G R B W Z` (plus `J K U Y I`, which are left-hand
on Dvorak).

Current defaults. The machine uses a **Dvorak** layout, so the letters are chosen for
where they land on Dvorak, not QWERTY. `H` and `T` are the right hand's index and middle
fingers on the home row. Staying inside `Win+Ctrl` keeps them in Windows' own
virtual-desktop modifier family (`Win+Ctrl+D`, `Win+Ctrl+F4`, `Win+Ctrl+arrows`).

| Chord | Dvorak position | Action |
|---|---|---|
| `Win+Ctrl+H` | right index, home row | palette: move the active window |
| `Win+Ctrl+T` | right middle, home row | palette: switch desktop, no move |
| *(unbound)* | | send active window to the last desktop created |

**Virtual-key codes follow the active keyboard layout.** `"H"` in the config means the
key that types `h` under the current layout, which on Dvorak is the physical QWERTY-J
position. Switching the layout to QWERTY would move these chords to the left hand.

Send-to-last-created is implemented but unbound: in practice typing two or three
characters into the palette is already fast enough. Set a chord to re-enable.

Run `scripts\probe-hotkeys.ps1` to re-check on any machine. Do not guess.

`RegisterHotKey` is used rather than a low-level keyboard hook, deliberately: it never
sees keystrokes it did not claim, so it cannot leak input or swallow keys. The cost is
that it handles keyboard chords only, which is why the mouse side button is not bound
by default. `XButton1` is browser Back, and a low-level mouse hook would have to
swallow it globally to claim it. The clean answer is to map a spare mouse button to one
of these chords in the mouse's own vendor software.

## Two traps worth remembering, 2026-08-05

**DWM cloaking cannot be used as a "hide this window" filter.**
Windows cloaks every window that sits on a virtual desktop other than the current one.
That is how it hides them. So filtering out cloaked windows, which is the standard recipe
for excluding suspended UWP ghosts from an Alt-Tab-style list, makes every other desktop
look empty: the first window-count implementation reported 21 windows on the current
desktop and 0 on the other 18.

The usable rule is positional. A cloaked window on the **current** desktop is a ghost,
because a real window there would be on screen. A cloaked window on any other desktop is
just off-screen and should be counted. `DesktopService.GroupWindowsByDesktop` implements
exactly that, and `Native.IsUserWindow` deliberately does not consider cloaking at all
since it has no desktop context to judge it with.

**WPF reports Alt+key as `Key.System`.**
`e.Key` is `Key.System` for any Alt combination and the real key is in `e.SystemKey`.
Matching on `e.Key` means every Alt binding silently never fires. `Alt+Enter` and
`Alt+Delete` were both dead on arrival because of this, and the failure mode is a key that
does nothing rather than an error. `PaletteWindow.OnKey` normalises this once, up front.

## The palette is a layered window, and that decides several things, 2026-08-24

`AllowsTransparency="True"` is what gives the palette rounded corners and a drop shadow.
It also makes it a layered window, and three separate design decisions fall out of that.

**Window previews have to be PrintWindow, not DWM thumbnails.** A DWM thumbnail
(`DwmRegisterThumbnail`) is the obvious way to show a live picture of another window, and it
is what Alt-Tab uses. It cannot be composited into a layered window at all. `PrintWindow`
with `PW_RENDERFULLCONTENT` hands back a bitmap instead, which draws anywhere. It is a
still rather than a live thumbnail, which for "which of these three Chrome windows is it"
is no loss.

Two things about `PrintWindow` worth knowing. It is a **synchronous message into the target
process**, so it must be called off the UI thread: an application that is not pumping
messages would otherwise freeze the palette mid-keystroke. And an application that declines
to render usually still returns success and leaves the bitmap untouched, so "did anything
get drawn" has to be answered by sampling pixels rather than by the return value.

Cross-desktop (cloaked) windows **do** capture successfully, which was the risk expected to
fail. Minimized ones do not, and are rejected up front via `IsIconic`.

**Every intermediate layout gets composited.** With `SizeToContent="Height"`, WPF applies
each new height to the HWND during the layout pass, and the window manager presents it on
its own schedule. So a measurement pass is not an implementation detail: it is a frame on
screen. The original code measured the list unbounded to work out the fixed chrome, then
capped it, which on a hundred-window search put a frame of the palette hanging off the
bottom of the monitor followed by a frame of it snapping back. The ceiling is now computed
and applied *before* the list is filled, so the fill produces one size and it is the one
that stays. As a bonus it is faster: an unbounded measure realises every virtualised row.

**Animate transforms, not the window.** Animating `Window.Width`/`Height` looks correct in
code and is visibly wrong: the resize and the reposition that belongs with it land in
different frames, because WPF hands each size to the window manager separately from
whatever `SetWindowPos` call the code makes. Two attempts at this were reverted. What works
is a window whose size never changes, with a `TranslateTransform` on the content animated
instead. That stays on the render thread and cannot desynchronise. Hence: the palette is its
full width from the moment it opens, and entering the window search walks the content left
rather than growing the window right.

**And pin the top edge.** Deriving the top from the current height means it moves on every
stage change, a frame or two after the resize that caused it. `_anchorY` is settled on first
placement and held for the session; each stage sizes its list to fit below that line. The
palette grows and shrinks downward from an edge that never moves.

Related, and cheap to forget: because the window reserves its full width even when the
preview is hidden, part of it is transparent and would otherwise swallow clicks. A handler
on the root grid dismisses the palette when a click lands there.

## The desktop list and the window search are one list, 2026-08-24

The `/` prefix is gone. The palette now opens with every desktop (recents first, so the
bare hotkey-Enter return-to-previous toggle survives) followed by every open window in Z
order, and a query ranks both kinds together. Search terms may land on a desktop name, a
window title or an application name, in any order; a term that only matches a window's
desktop name still counts, scored below title and app hits, so "comm" surfaces the Comm
desktop and everything on it. Enter on a window row focuses it; Ctrl/Alt+Enter on a window
row treats it as the desktop it lives on and moves the captured window there.

Two consequences of the merge:

- **The stage slide is gone.** With windows in the list from the first frame, the content
  no longer walks left to uncover the preview; the window is its full width from open and
  the preview panel *fades* in when a window row is highlighted and out over desktop rows.
  Opacity only, never layout, so the list cannot reflow as the selection crosses mixed
  rows. The "animate transforms, not the window" account above still holds — it is why the
  fade is the mechanism rather than a resize — but the TranslateTransform itself is gone.
- **Opening the palette now pays the window enumeration** that `/` used to defer: a few
  hundred milliseconds on a machine with a lot of windows, on the UI thread, before the
  first frame. The per-window COM and title-cleaning caches still make repeat keystrokes
  cheap. Making the enumeration async remains the real fix and remains non-trivial (the
  virtual-desktop interfaces are apartment-bound).

Rename, reorder and delete must check the row is a desktop row, not just that it carries a
`DesktopId` — window rows carry the id of the desktop they sit on too, and F2 on a window
would otherwise rename the desktop underneath it.

## Testing the palette needs an unelevated instance, 2026-08-24

Synthetic input cannot reach a higher-integrity process (UIPI), and the autostart task runs
at highest privileges. So any script that drives the palette with `keybd_event` or `SendKeys`
silently does nothing against the installed instance. Stop the task, launch `dist\Roost.exe`
directly, test, then re-run `scripts\publish.ps1` to put the elevated one back.

Two more traps in that harness. `SendInput` with `KEYEVENTF_UNICODE` does **not** produce a
WPF `TextInput` event for `/`, because a bare `WM_CHAR` without a real key-down does not
reach the input stack the way WPF reads it; `SendKeys.SendWait('/')` does. And any script
calling `GetWindowRect` must `SetProcessDPIAware()` first, or the rectangle it gets back is
virtualised and every screenshot is cropped wrong.

## A switch is not done when `SwitchDesktop` returns, 2026-08-29

Two reports, one cause underneath the first: creating a desktop by name and pressing Enter
created it and stayed put, and so did picking that same desktop out of the list afterwards.
The log said `switched to {…}` both times. The screen disagreed.

`SwitchDesktop` moves the view but leaves the *foreground* on the window that had it, which
is on the desktop we just left. When the palette closes, Windows restores activation to that
window, and activating a window on another desktop takes Windows there. So the switch lands
and is undone two frames later. `SwitchTo` already defended against this by activating a
window belonging to the destination — but the branch for a destination with no windows read
"nothing is holding the foreground that we care about either, so there is nothing to defend
against", which is backwards. An empty desktop needs the anchor more, not less, and the one
desktop guaranteed to be empty is the one you just created.

Anchoring on the shell window (which belongs to no virtual desktop) fixes the common case
and is *not* enough on its own. Measured: `SetForegroundWindow` returned **true** and the
view still left the destination 118 ms later. Roughly half the attempts stuck. Windows is
entitled to hand the foreground back and sometimes does.

So the switch is now verified rather than trusted. `DesktopService.HoldSwitch` arms a
dispatcher timer for ~720 ms (6 × 120 ms) that re-switches if the view has drifted. It
outlives the palette deliberately: the drift happens *because* the palette closed, so
nothing owned by the palette can be the thing that watches for it. Bounded so a desktop that
will not hold cannot become a fight, and short enough that a deliberate `Win+Ctrl+arrow` a
moment later is not yanked back.

`scripts\empty-desktop-switch.ps1` is the regression test. It needs an unelevated instance
for the reason in the section above, and restores the elevated one when it finishes.

## The go-back toggle needs the current desktop out of the way, 2026-08-29

`Win+Ctrl+H, Enter` is meant to be a toggle back to the desktop you came from, the way
Alt+Tab returns to the last window. Two things broke it.

The recent list was ordered without excluding the desktop you are standing on. It reaches
the head of that list constantly — leaving a desktop records it, and returning by any route
the palette does not see (`Win+Ctrl+arrows`, Task View, a taskbar click) leaves it top of the
list with you on it. Then the top row is where you already are and Enter does nothing.

And the same list doubles as "where I have sent windows", so a move-and-stay put a desktop
you never visited on the top row. `AppState.PreviousDesktop` is now tracked separately and
always sorts first; `RecentDestinations` keeps its original job.

## Never measure chrome by subtracting from a SizeToContent window, 2026-08-29

The palette hung 98 px off the bottom of a 4K panel at 150%, with the window already shoved
flush against the top edge by `KeepOnScreen`. Not mispositioned — too tall by exactly its own
chrome.

`PrepareHeight` sized the list as `budget - chrome`, where `chrome` was
`ActualHeight - Items.ActualHeight`. On a window with `SizeToContent="Height"` the window's
own `ActualHeight` trails its content by a dispatcher cycle, which `CentreOn` already
documents for a different reason. `UpdateLayout()` does not close that gap: it settles the
element tree, not the HWND. So right after `Show()` the subtraction ran against a height from
before the list was filled, clamped to zero at `Math.Max(…, 0)`, and the list was handed the
whole screen as its ceiling. Finished window = budget + chrome, every time.

Measured on the real machine, big screen, work area 2088 px at 150%:

| | budget | chrome | list ceiling | window |
|---|---|---|---|---|
| constructor pass (no window yet) | 1372 | 38 | 1334 | — |
| old, after `Show()` | 1372 | 144 | 1228 | 1457 → **2186 px, 98 off** |
| new, after `Show()` | 1372 | 229 | 1143 | 1372 → 2058 px, 21 px clear |

The fix adds the chrome up from the elements instead: root margin, banner plus its bottom
margin, and `MainPanel.ActualHeight - Items.ActualHeight` for the panel's own trim. Those all
come from `UpdateLayout`, which is synchronous and has settled. Real chrome is 229 units, so
the old path was under-measuring by 85 — about three rows, and one screen edge.

The general rule: on this window, anything that needs to know how tall the palette is must
ask the element tree, never the `Window`. `CentreOn` already does (it reads `ActualHeight`
only after `Reposition`'s `UpdateLayout`, and positions in physical pixels itself).

`scripts\check-palette-fit.ps1` opens the palette once and reports the fit against the work
area with a screenshot; `scripts\probe-palette-rect.ps1` is the passive version that watches
without touching input, for when the machine is in use.

## Delete is a bare key, which means sharing it with the search box, 2026-08-29

`Alt+Delete` became `Delete`. The palette has no modal state — the search box always has
focus — so a bare `Delete` collides with forward-delete in the text box.

Resolved by `QueryTakesDelete`: the box keeps the key only when it has a selection or text to
the right of the caret, which is exactly when forward-delete would have done something there.
After typing a filter the caret sits at the end, so `Delete` does what the footer says. Move
the caret back into the text and it edits, as anyone would expect. No modifier, no mode, and
no case where a keystroke is silently swallowed.

## Closing windows: built, then pulled out, 2026-08-29

`Delete` on a window row briefly closed that window, with a confirmation stage, a
`_closedWindows` set to hide it from the list before `WM_CLOSE` had actually taken effect,
and `Native.CloseWindow`. Removed the same day. Recorded here because the reasoning matters
more than the code, and because it will come up again.

Two things killed it. The small one: after a close the palette came back with the search text
still in the box, and since the window row was now hidden the only remaining row was
**Create desktop "blah"** — one reflexive Enter from a junk desktop. The header also still
offered to move the window that had just been closed, because it was the captured one.

The larger one: every other thing Roost does is something Windows does badly or not at all.
Closing a window is not — Task View has an X on hover, Alt-Tab closes with Delete, and the
window has its own button. It was the only irreversible action in a tool that is otherwise
navigation, and it needed a confirmation stage, a hidden-row mechanism and a key-collision
rule to pay for a capability that already existed three times over.

If it comes back, the shape to try is different: an option at the desktop-delete stage to
**close** a desktop's windows rather than relocate them. Deleting a finished project's
desktop currently dumps its windows onto another one, which is rarely what anyone wants, and
that version is genuinely something Windows cannot do. It also arrives with a confirmation
already built, because that stage is a question either way.

## Any path to closing must set the closing flag, 2026-08-29

`Cancel` guards on `_closing` so the `Deactivated` handler cannot re-enter it, but only paths
inside `PaletteWindow` were setting the flag. Pressing the hotkey a second time closes the
palette from `App.OpenPalette` instead; that `Close()` raises `Deactivated` part way through,
`Cancel` saw the flag still false and called `Close()` again on a window already closing,
which throws `InvalidOperationException`. The user got "Something went wrong" from the tray
for pressing the hotkey twice.

Now `OnClosing` sets the flag, so every route is covered. Worth remembering generally: on
this window, state that guards re-entry belongs in the WPF lifecycle override, not in the
method that happens to start the close.

## Chrome puts its own windows back after a restart; nothing else does, 2026-09-09

Bill's report was that a Windows restart dumps every window on the first desktop. The
evidence from the 2026-09-09 update restart (00:48, sign-in 06:34) was more specific: 118
windows, 66 on Comm, and the other 52 already on the right desktops with Roost having logged
exactly one move. Chrome's session files under `User Data\Default\Sessions` contain the
virtual desktop GUIDs (upper-case ASCII), and the per-desktop Chrome window counts matched
the palette's exactly (Med 3, Ground Model 4). Chromium stores a per-window "workspace" and
replays it through the documented `IVirtualDesktopManager::MoveWindowToDesktop`, which is
allowed for a process's own windows, at window creation. Two caveats from its own design
doc: it only re-reads a window's desktop when the window regains focus, so a window Roost
moved and nobody clicked into again comes back on its old desktop; and a window created
before Explorer's desktop service is up (Roost itself saw `0x80040154` for five seconds
after logon) falls back to the current desktop.

Electron does not expose any of this, so Obsidian, Slack, WhatsApp, Terminal and Task
Manager always land on the first desktop. That pile is what sort mode is for.

Consequence for design, and Bill's explicit decision: **Roost never moves anything on its
own after a restart.** Two systems with opinions about the same Chrome window would fight,
visibly. The record makes suggestions; every move is an Enter.

Desktop GUIDs, names and order persist across reboots (same GUIDs in the Aug 24 and Sep 9
logs), so a record keyed by desktop GUID survives a restart.

## A picture of a minimized window, 2026-09-09

Windows has none to give. `PrintWindow` on an iconic window draws nothing; DWM thumbnails of
one degrade to whatever DWM last had, and cannot be composited into this layered window
anyway; Alt-Tab gets its thumbnails through undocumented DirectComposition entry points that
hand back a visual, not a bitmap. So the only picture of a minimized window is one taken
earlier. `WindowLedger` and `PictureStore` do exactly that: a `EVENT_SYSTEM_FOREGROUND` hook
photographs the window that just lost the foreground (fully drawn, about to be covered), a
`EVENT_SYSTEM_MINIMIZESTART` hook catches a minimize while the window is still drawn, and a
three-minute sweep photographs a few windows that have no picture yet. Pictures are PNGs at
960 px wide, one per record, in `%LOCALAPPDATA%\Roost\pictures`.

The other route, verified the same day: `ShowWindow(SW_SHOWNOACTIVATE)` restores a minimized
window without activating it, `PrintWindow` then works, and `ShowWindow(SW_SHOWMINNOACTIVE)`
puts it back. On another desktop the window is cloaked throughout, so nothing is visible and
neither the current desktop nor the foreground window changed (measured). On the current
desktop the window appears behind the topmost palette, which is the F4 "show it" key:
Bill's Win+Tab habit (open it, then move it) as one keystroke that keeps the typing focus.
One thing to know: a Chrome window restored this way after a long minimize came back with
its frame, tab strip and address bar drawn and the page body white, because Chrome had put
the tab to sleep. The picture-on-leave record covers that case; F4 is the fallback.

**Cloaked windows no longer capture reliably, 2026-09-09.** The 24 August note that
cross-desktop windows "do capture successfully" held for windows that had been looked at
recently. Measured across all 110 windows in the afternoon: on the current desktop 33 of 45
non-minimized windows gave a usable frame, on other desktops 17 of 45, and of 12 minimized
windows on other desktops restored invisibly, 5. The failures are all Chrome and Obsidian:
Chromium's occlusion tracker treats a covered window, or one on another virtual desktop, as
hidden, stops rendering it, and after a while drops the frame, so `PrintWindow` returns
nothing (all transparent) or the frame with a white page. Raising a covered window behind
the palette did not make Chrome repaint within a second or two either.

Consequence: a live picture is a bonus, not the plan. The record is the plan, and it has
to be fed while windows are visible. Besides the foreground-change hook, Roost now
photographs every drawing window on a desktop about a second after you arrive on it
(`App.CaptureDesktop`), and the sweep prefers windows on the current desktop and leaves a
window that failed alone for two hours. The stored picture is what the palette shows for
anything that will not draw, with a caption that says so.

## What the first end-to-end run of sort mode found, 2026-09-09

`scripts\sort-mode.ps1` drives the published exe through create-desktop, F3, filter, the
picker, marking, typed destinations, F3 on a highlighted desktop, Delete, and a desktop
switch, and reads the palette back through UI Automation (WPF exposes every TextBlock, so
headers, echoes and rows can be asserted, not guessed). Three product bugs came out of it,
none of which hand testing had shown:

- **Esc after sorting dragged the view to wherever the last window went.** `Cancel` handed
  the foreground back to the captured window, which sort mode had just moved. Same trap as
  the 2026-08-06 move-and-stay note, reached from a new direction. `Cancel` now anchors on
  the current desktop unless the captured window is still on it.
- **F3 straight after opening sorted the wrong desktop.** The top row on an empty query is
  the desktop you came *from*; "sort the highlighted desktop" therefore has to mean "the
  one you picked", i.e. only when you typed or arrowed.
- **A desktop switch that produces no foreground change** (to an empty desktop, or from a
  script) never reached the foreground hook, so arrival photographs did not happen. The
  current desktop is polled once a second instead.

Harness lessons, expensive enough to write down: Notepad on Windows 11 is single-instance
and hands a test the user's own window (this closed one with unsaved work; Notepad's
session restore brought it back). Every console, including `-WindowStyle Hidden`
PowerShell, is hosted by Windows Terminal, which puts a new window beside the last one,
possibly on another desktop, and activates it. `wscript` message boxes are the scratch
windows that behave. `FindWindow` from PowerShell does not find the palette (a null class
marshals as an empty string); enumerate by class `HwndWrapper[Roost;*` instead. `$home` is a
PowerShell automatic variable. The test refuses to press Enter or Delete unless the filtered
queue reads as exactly the scratch windows it created.

## Reading a browser's tabs through UI Automation, 2026-09-09

`AutomationElement.FromHandle(hwnd).FindAll(Descendants, ControlType.TabItem)` returns
Chrome's tab strip. Verified on 85 Chrome windows, 34 of them minimized: it answered for a
window on the current desktop (385 ms, the first question wakes the accessibility tree), one
on another desktop (33 ms) and a minimized one (42 ms). Three things to handle, all in
`BrowserTabs.cs`:

- the accessible name carries Chrome's hover card: `"Inbox - Memory usage - 30.0 MB"`;
- a web page's own tab controls come back as TabItems too (Chrome's "What's New" page did),
  so group by parent and drop any group with `Chrome_RenderWidgetHostHWND` among its
  ancestors;
- the front tab is `SelectionItemPattern.IsSelected`.

Cost: the first query flips Chromium into accessibility mode for all its renderers; it turns
that off again about 30 seconds after the last query (Chromium's auto-disable, shipped in
M99). So tabs are only ever read for windows the palette is showing, never on a timer, and
`ShowBrowserTabs` is the switch if Chrome ever feels slower with the palette up. Electron
apps share `Chrome_WidgetWin_1` but have no tab strip, so the check is by process name.

## Hotkey moved to Win+`, 2026-09-09

Bill asked for two keys, both far left, like Win+A. Probed with `RegisterHotKey`: Win+A,
Win+Q, Win+S, Win+Z, Win+W, Win+X, Win+Tab, Win+1, Win+F1 and Win+Space are all held by
Windows and refused. Free: Win+`, Win+Esc, Win+' (the Dvorak key above A, which is Q on
QWERTY and therefore layout-dependent), and the Caps Lock chords, which were not chosen
because Caps Lock may still toggle. Shift+Win alone is not possible with `RegisterHotKey`;
it would need the low-level keyboard hook this app deliberately does not install.
Win+` is the same physical key on every layout. The parser already knew `Backtick`.

## Sort mode: decisions that took a moment, 2026-09-09

- **Space cannot be the mark key** outright: it is the search box's word separator. It marks
  when the box is empty and types otherwise; `Ctrl+Space` always marks.
- **Suggestions come from a scored record, never a rule.** Identity across a restart is
  process name plus displayed title with the unread-count prefix stripped; two candidates on
  different desktops are separated by window position and size, because Chrome and most apps
  restore their bounds. The reasoning is printed on the row so a wrong guess is visible
  before Enter.
- **The grid shares the list's rows and selection.** A second `ListBox` bound to the same
  `Row` objects minus the separator, selection mirrored both ways. Pictures are taken
  sequentially on one worker, in list order, because sixty `PrintWindow`s at once would
  stall every app on the desktop.
- **The grid was tried three ways in one afternoon and set aside.** Inside the list panel
  (tiles too small, black space); as a third panel beside a big preview (the preview was
  redundant); as the whole right side with the list thin and tabs under the grid. Bill's
  verdict after using it: sorting is done one window at a time, and the desktop row's
  mosaic already answers "what is on here". Sort mode is now list plus preview like every
  other stage; `SortShowGrid` in the config brings the last version back.
- **Closing windows is back, in the sort queue only.** The 2026-08-29 reasoning stands for
  the main list (Windows offers it three ways there). In a triage queue after a restart,
  "close it" is the other half of "send it somewhere" and belongs next to it. `WM_CLOSE`
  is posted, not sent, so an app's own save prompt cannot block the palette, and the row
  leaves the queue at once because the window may take a moment to go.
- **A flat white frame is a blank frame.** `PrintWindow` on an Electron window that has
  stopped painting (occluded for a while) returns its white background with no error and
  no transparency, so the old "any ink?" test passed it. `IsBlank` now also rejects a frame
  whose 12x12 sample has no colour spread. Seen on Obsidian windows in the Comm mosaic.

## Searching Obsidian's back tabs, 2026-11-08

A window title only names the front note, so a note sitting in a back tab could not be found.
The search now also matches every tab in `workspace.json` (already read for sort mode's tab
counts) and gives each back tab that matches its own row: the tab's title, "Obsidian · tab
behind <front note>", scored 50 under the same words on a front tab. A back-tab row needs at
least one term in the tab's own title, or "obs" alone would list every tab Obsidian has open.
The parsed file is cached until its write time changes, so a keystroke costs a stat, not a
parse, across Bill's 17 popouts.

Enter focuses the window, waits until it really has the foreground (keys sent earlier land
on whatever had focus before, often the previous desktop's window), then waits again until
`workspace.json`'s top-level `active` leaf is one of this window's tabs. That second wait is
the expensive discovery: the go-to-tab keys act on Obsidian's *active tab*, which is
vault-wide and follows window focus only after a delay. The first version pressed the keys
120 ms after focus; Obsidian applied them to the popout Bill had used last and raised that
one instead, leaving the target window behind it and untouched. Bringing a popout to the
front with no click or keystroke did move `active` to it, and the file was rewritten about a
second later, so polling the file is the signal. Then it presses Obsidian's default
go-to-tab keys: Ctrl+1 to Ctrl+8, Ctrl+9 for the last tab, Ctrl+Tab and
Ctrl+Shift+Tab to step to a ninth-or-later tab from the nearer end. Roost runs elevated and
Obsidian does not, and input from higher to lower integrity is allowed, so this works where
the test harnesses' synthetic input does not. Two cases only focus the window: the window is
split into several tab groups (the keys act on the focused group and nothing outside
Obsidian says which that is; the file's top-level `active` is vault-wide, not per window),
or the vault's `hotkeys.json` rebinds any of those commands. If `active` has not moved within
three seconds, no keys are sent: a key that lands on the wrong popout raises it.

The preview for a back-tab row is the note's own text (the `.md` file named in the leaf's
`state.state.file`, lightly de-markdowned), not a picture of the window. A picture can only
show the front tab, and Bill read it as the search having found the wrong note. A back tab
cannot be photographed without switching to it on screen.

The obvious alternative, an `obsidian://open?vault=&file=` link, was not used: it opens the
note in Obsidian's active window, not the one that already holds it. Not tested here; worth
an experiment if the keystrokes ever prove fragile.

Chrome's back tabs are the same idea through UI Automation and are not done; see the
browser-tabs bullet below for the cost.

## Graphics driver resets, 2026-12-17

On 2026-12-16 at 8:33 AM the NVIDIA driver crashed and recovered (System log, `nvlddmkm`
events 14 and 153). Roost had been running since 12-11 and looked fine: the tray icon was
there and the three-minute sweep kept logging. But the next hotkey press, half an hour later,
threw `COMException: UCEERR_RENDERTHREADFAILURE (0x88980406)` from `HwndTarget`, and so did
every press after it for the next day. The palette never appeared; the user saw "Something
went wrong" toasts.

WPF does not recover from this. The render thread (the one that composites every WPF window
in the process) dies with the device, and the media context stays bound to the dead channel,
so every later resize, layout or flush rethrows. Swallowing the exception, which the
dispatcher handler always did, only keeps a process alive that can no longer draw. The only
cure is a new process.

So `App.RestartAfterRenderFailure` shuts down cleanly and `OnExit` starts a fresh copy of the
exe once the single-instance lock is released. Points that were decided rather than obvious:

- **The replacement inherits elevation** because it is a child of the elevated process. It
  does not go back through the logon task; the task just shows as ended, which nothing reads.
- **The failure arrives in bursts** (six inside a millisecond), so a flag stops the burst
  starting six replacements.
- **No restart within a minute of starting.** A driver that stays broken would otherwise
  loop forever. A copy that fails that early reports once and stays down.
- **The failure is only noticed on the next draw.** The palette is not on screen between
  uses, so nothing throws at the moment of the reset. The first hotkey press after a reset
  still fails once; the restart takes about two seconds and the press after that works.
  Catching it earlier would mean listening for device loss, which WPF does not expose.
- **Software rendering was not chosen** (`RenderOptions.ProcessRenderMode`), though it would
  sidestep the GPU entirely: the palette's layered window and its animations are exactly
  where software rendering costs most, to cover an event seen once in three months.

### A second kind of dead palette, 2026-12-20

Three days into the restarted process, every hotkey press logged the open as normal
(`hotkey MoveWindow`, `palette height`) and then the palette was simply gone: no window
visible, no exception, no `UCEERR` line, and no display-driver event in the System log.
Each press built a fresh `PaletteWindow`, which means the previous one had already closed,
so it was most likely shown and immediately deactivated (the `Deactivated` handler cancels
silently). A restart of the process fixed it; the cause was not found.

Nothing in the log could tell these cases apart, so `ShowPalette` now logs whether the
window is visible, where it landed, whether `Activate` succeeded and whether it really holds
the foreground, and `Deactivated` logs how long the palette lived and what took the
foreground. If it recurs, those two lines are the place to start.

## Deferred / known limitations

- **Elevation. UNVERIFIED.** The assumption is that moving a window owned by an elevated
  process requires this app to be elevated too, since UIPI blocks a lower-integrity
  process from affecting a higher one. It is a reasonable assumption but it has **not been
  tested**, and the move goes through a COM call into Explorer rather than a direct
  window-message, so it may well work unelevated. Test it by running something elevated
  (an admin terminal), focusing it, pressing the move hotkey, and checking the log for
  `E_ACCESSDENIED`. Autostart runs elevated anyway, so this costs nothing either way,
  but the claim should not be repeated as fact until someone checks.
  Note this does rule out the `Run` registry key for autostart, which would show a UAC
  prompt every logon; hence the Scheduled Task with highest privileges.
- **Logging is not optional.** An elevated resident app has no console to watch, so
  file logging goes in from day one.
- **Pinned windows.** A window set to "show on all desktops" silently ignores a move.
  Detect via `IVirtualDesktopPinnedApps` (or the move being a no-op) and unpin first,
  otherwise the tool looks broken.
- **XButton1 is browser Back.** Swallowing it with a low-level mouse hook breaks Back
  globally. Preferred solution is to map a spare mouse button to an obscure keyboard
  chord in the mouse vendor's own software and bind that; otherwise require a modifier
  alongside XButton1.
- Explorer crashes and major Windows updates can scramble desktop order and
  occasionally drop names. Keep a GUID → name JSON sidecar so names can be restored.
- **Searching browser tabs by title** is the natural next step once tab lists exist, but it
  means asking every browser window for its tabs on every palette open, which keeps Chrome
  in accessibility mode for as long as the palette is used. Not done until the cost of the
  on-demand version has been lived with.
- Capture the foreground HWND **before** showing the palette. The palette must take
  focus in order to receive typing.
- **Entering the window search costs a few hundred milliseconds** on a machine with a lot
  of windows, because the enumeration is synchronous on the UI thread. The two expensive
  per-window lookups (the COM call for a window's desktop, and the title-cleaning regexes)
  are cached for the life of the list, which takes most of it off repeat keystrokes, but the
  first pass still pays. Making the enumeration async is the real fix and is not trivial:
  the virtual-desktop interfaces are apartment-bound.
- **WinForms is enabled in Roost.App** for the tray icon, which puts `System.Drawing` in
  scope everywhere and makes `Brush`, `Color`, `Pen`, `FontFamily`, `Point`, `FlowDirection`
  and `PixelFormat` ambiguous. Every file that touches both worlds carries alias `using`
  directives at the top. Adding a new UI file without them fails to compile on CS0104.

## Scope decisions

In v1, beyond the base workflow:

- Type-to-search palette is the primary UI, not a popup menu. A 14-item menu
  reproduces the scrolling problem the tool is meant to eliminate.
- Recent destinations sorted to the top of an empty query.
- Send-to-last-created-desktop on its own hotkey. The real workflow is "create Project
  A, then send five more windows there".
- Switch-only mode (same palette, no window move) as a Win+Tab replacement.

Deferred out of v1:

- "Move all windows of the same process." Chrome and Electron apps expose many hidden
  and helper top-level windows; doing this blind is a footgun. Needs a confirmation
  step listing exactly what will move.
- Multi-window marking mode.
- Browser-specific integration for inactive tabs. Window-title search covers top-level
  Windows windows; inactive browser tabs are not independently enumerable through Win32.
