using System.Windows;
using System.Windows.Threading;
using Roost.Interop;

// This project enables both WPF and WinForms (the latter only for the tray icon and
// Screen), so several type names exist in both. Alias the WPF ones explicitly rather
// than fully qualifying every use site.
using Application = System.Windows.Application;

namespace Roost.App;

/// <summary>
/// Tray-resident host. Owns the services, wires the hotkeys to the palette, and is the
/// only place that decides whether a given foreground window is something we should
/// act on.
/// </summary>
public partial class App : Application
{
    /// <summary>Guards against a second copy fighting over the same hotkeys.</summary>
    private static Mutex? _singleInstance;

    private Config _config = new();
    private AppState _state = new();
    private DesktopService? _desktops;
    private TrayHost? _tray;
    private HotkeyService? _hotkeys;
    private PaletteWindow? _palette;
    private HelpWindow? _help;

    // ---- remembering windows ----
    //
    // The record of where windows live and what they look like. Fed from three places: the
    // palette (every list read), the foreground hook (the window you just left gets its
    // picture taken while it is still drawn), and a slow sweep for windows never focused.

    private WindowLedger? _ledger;
    private IntPtr _foregroundHook;
    private IntPtr _minimizeHook;
    private Native.WinEventProc? _hookProc; // held so the GC cannot collect the callback
    private IntPtr _lastForeground;
    private Guid? _lastDesktop;
    private DispatcherTimer? _sweep;
    private DispatcherTimer? _arrival;
    private DispatcherTimer? _desktopWatch;

    /// <summary>Windows a picture could not be taken of, and when. A covered or cloaked
    /// Chrome window that has dropped its frame stays that way; asking every sweep is waste.</summary>
    private readonly Dictionary<IntPtr, DateTime> _captureFailed = [];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Closing the palette must not exit the app; there is no main window.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Logging comes first so a second instance losing the race is visible in the log.
        // It used to be initialised after the check, which made that case leave no trace
        // at all: the logon task appeared to start and stop for no reason.
        Log.Init();

        _singleInstance = new Mutex(initiallyOwned: true, "Roost.SingleInstance", out var isFirst);

        if (!isFirst)
        {
            // Exit quietly. This deliberately does NOT show a dialog: the app is normally
            // started by a logon scheduled task, and a modal message box there blocks the
            // process indefinitely behind a window the user may never find, possibly on
            // another virtual desktop. The already-running instance owns the tray icon and
            // the hotkeys, so there is nothing useful for this one to say.
            Log.Warn("another instance already holds the single-instance lock, exiting");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true; // a resident tray app should survive a bad action

            if (IsRenderThreadFailure(args.Exception))
            {
                RestartAfterRenderFailure(args.Exception);
                return;
            }

            Log.Error("unhandled UI exception", args.Exception);
            _tray?.ShowError($"Something went wrong: {args.Exception.Message}");
        };

        _config = Config.Load();
        _state = AppState.Load();

        _desktops = new DesktopService();

        if (_config.RememberWindows)
            StartRemembering();

        var status = _desktops.CanMoveWindows
            ? $"{_desktops.List().Count} desktops"
            : "moving windows unavailable";

        _tray = new TrayHost(_config, status);
        _tray.ExitRequested += () => Shutdown();
        _tray.ReloadRequested += Reload;
        _tray.HelpRequested += ShowHelp;

        if (!_desktops.CanMoveWindows)
        {
            Log.Warn($"desktop interfaces unavailable at startup: {_desktops.Unavailable}; will retry");
            ScheduleRetry();
        }

        RegisterHotkeys();

        Log.Info("startup complete");
    }

    // -----------------------------------------------------------------------
    // remembering windows
    // -----------------------------------------------------------------------

    private void StartRemembering()
    {
        _ledger = WindowLedger.Load();
        Log.Info($"window record loaded, {_ledger.Count} records, boot {WindowLedger.BootTime:u}" +
                 (_ledger.HasHistoryFromEarlierBoot ? $", history from {_ledger.PreviousBoot:u}" : ""));

        // Out-of-context hooks deliver on this thread's message loop. Both hooks share one
        // callback; the event id says which fired.
        _hookProc = OnWinEvent;
        _foregroundHook = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _hookProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _minimizeHook = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZESTART,
            IntPtr.Zero, _hookProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

        _lastForeground = Native.GetForegroundWindow();
        _lastDesktop = _desktops?.GetCurrentDesktopId(_lastForeground);

        // Arriving on a desktop is the other moment that matters. Chrome and Obsidian stop
        // drawing a window that is covered or on another desktop and drop its frame after a
        // while, so windows there cannot be photographed on demand (measured 2026-09-09: 17 of
        // 45 windows on other desktops, 5 of 12 minimized ones even after restoring them). The
        // ones on the desktop you just switched to are all drawing now. Polled once a second
        // rather than inferred from foreground changes: a switch to a desktop whose windows do
        // not take the foreground (an empty one, or Task View's own) produces no foreground
        // event at all, which the first end-to-end test found.
        _desktopWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _desktopWatch.Tick += (_, _) =>
        {
            var now = _desktops?.GetCurrentDesktopId(Native.GetForegroundWindow());
            if (now is not null && now != _lastDesktop)
            {
                _lastDesktop = now;
                ScheduleArrivalCapture(now.Value);
            }
        };
        _desktopWatch.Start();

        // The sweep catches windows that were never focused since Roost started, so the
        // mosaic and the sort queue have pictures for them too. Slow on purpose.
        _sweep = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        _sweep.Tick += (_, _) => Sweep();
        _sweep.Start();

        // Windows Update restarts do announce themselves; a crash does not, which is why
        // the record is also saved on every sweep and every palette open.
        SessionEnding += (_, _) => _ledger?.Flush();

        ScheduleRestartNotice();
    }

    private void OnWinEvent(IntPtr hook, uint eventId, IntPtr hWnd, int objectId, int childId, uint thread, uint time)
    {
        if (objectId != Native.OBJID_WINDOW || hWnd == IntPtr.Zero)
            return;

        try
        {
            if (eventId == Native.EVENT_SYSTEM_FOREGROUND)
            {
                var previous = _lastForeground;
                _lastForeground = hWnd;

                // The window that just lost the foreground is fully drawn and about to be
                // covered: the best moment there is to photograph it.
                if (previous != IntPtr.Zero && previous != hWnd)
                    Remember(previous, picture: true);

                Remember(hWnd, picture: false);

            }
            else if (eventId == Native.EVENT_SYSTEM_MINIMIZESTART)
            {
                // Still drawn at this point; a moment later PrintWindow gets nothing.
                Remember(hWnd, picture: true);
            }
        }
        catch (Exception ex)
        {
            Log.Error("window hook failed", ex);
        }
    }

    /// <summary>
    /// Updates one window's record and, if asked and due, takes its picture on a worker
    /// thread. Ignores anything that is not a user window and anything of ours.
    /// </summary>
    private void Remember(IntPtr hWnd, bool picture)
    {
        if (_ledger is null || _desktops is null || !Native.IsUserWindow(hWnd))
            return;

        Native.GetWindowThreadProcessId(hWnd, out var owner);
        if (owner == (uint)Environment.ProcessId)
            return;

        var faces = new WindowFaces();
        var face = faces.Of(hWnd);
        var title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);
        var record = _ledger.Touch(hWnd, _desktops.GetWindowDesktopId(hWnd), face, title);

        if (!picture || Native.IsIconic(hWnd))
            return;

        if (record.Pictured is { } last && DateTime.UtcNow - last < PictureStore.MinInterval)
            return;

        Task.Run(() =>
        {
            if (PictureStore.Capture(hWnd, record))
                _ledger.MarkDirty();
        });
    }

    private void ScheduleArrivalCapture(Guid desktop)
    {
        _arrival?.Stop();
        _arrival = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        var passes = 0;
        _arrival.Tick += (_, _) =>
        {
            // Two passes: right after the switch animation, and again three seconds later
            // for apps that take a moment to start painting once they are on screen.
            CaptureDesktop(desktop);

            if (++passes >= 2)
                _arrival.Stop();
            else
                _arrival.Interval = TimeSpan.FromSeconds(3);
        };
        _arrival.Start();
    }

    /// <summary>
    /// Photographs every drawing window on a desktop: the ones without a picture first, then
    /// any whose picture is more than half an hour old. Sequential on a worker, since each
    /// PrintWindow is a message into the app and a dozen at once would be felt.
    /// </summary>
    private void CaptureDesktop(Guid desktop)
    {
        if (_ledger is null || _desktops is null)
            return;

        try
        {
            var faces = new WindowFaces();
            var stale = DateTime.UtcNow.AddMinutes(-30);
            var due = new List<(IntPtr Handle, WindowRecord Record)>();

            foreach (var hWnd in Native.GetUserWindows())
            {
                Native.GetWindowThreadProcessId(hWnd, out var owner);
                if (owner == (uint)Environment.ProcessId || Native.IsIconic(hWnd) || Native.IsCloaked(hWnd) != 0)
                    continue;

                if (_desktops.GetWindowDesktopId(hWnd) != desktop)
                    continue;

                var face = faces.Of(hWnd);
                var title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);
                var record = _ledger.Touch(hWnd, desktop, face, title);

                if (_captureFailed.TryGetValue(hWnd, out var failed) && failed > DateTime.UtcNow.AddMinutes(-20))
                    continue; // gave nothing a moment ago; it has not started drawing since

                if (record.Pictured is null || record.Pictured < stale)
                    due.Add((hWnd, record));
            }

            if (due.Count == 0)
            {
                Log.Info($"arrived on {desktop:B}: every window here has a recent picture");
                return;
            }

            var batch = due.OrderBy(d => d.Record.Pictured ?? DateTime.MinValue).Take(16).ToList();

            Task.Run(() =>
            {
                var results = new List<(IntPtr Handle, bool Ok)>();
                foreach (var (hWnd, record) in batch)
                    results.Add((hWnd, PictureStore.Capture(hWnd, record)));

                var taken = results.Count(r => r.Ok);
                Log.Info($"arrived on {desktop:B}: photographed {taken} of {batch.Count} windows");

                Dispatcher.BeginInvoke(() =>
                {
                    foreach (var (hWnd, ok) in results)
                    {
                        if (ok)
                            _captureFailed.Remove(hWnd);
                        else
                            _captureFailed[hWnd] = DateTime.UtcNow;
                    }
                });

                if (taken > 0)
                    _ledger.MarkDirty();
            });
        }
        catch (Exception ex)
        {
            Log.Error("arrival capture failed", ex);
        }
    }

    /// <summary>
    /// Every few minutes: refresh every window's record, photograph a few that have no
    /// picture yet or a stale one, and save. Windows on the current desktop first, since they
    /// are the ones actually drawing; a window that failed recently is left alone, because a
    /// Chrome window that has dropped its frame will fail again until it is looked at.
    /// </summary>
    private void Sweep()
    {
        if (_ledger is null || _desktops is null)
            return;

        try
        {
            var faces = new WindowFaces();
            var foreground = Native.GetForegroundWindow();
            var current = _desktops.GetCurrentDesktopId(foreground);
            var stale = DateTime.UtcNow.AddHours(-4);
            var retryAfter = DateTime.UtcNow.AddHours(-2);
            var due = new List<(IntPtr Handle, WindowRecord Record, bool Here)>();
            var total = 0;
            var pictured = 0;

            foreach (var hWnd in Native.GetUserWindows())
            {
                Native.GetWindowThreadProcessId(hWnd, out var owner);
                if (owner == (uint)Environment.ProcessId)
                    continue;

                var face = faces.Of(hWnd);
                var title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);
                var desktop = _desktops.GetWindowDesktopId(hWnd);
                var record = _ledger.Touch(hWnd, desktop, face, title);

                total++;
                if (record.Pictured is not null)
                    pictured++;

                if (hWnd == foreground || Native.IsIconic(hWnd))
                    continue;

                if (record.Pictured is not null && record.Pictured >= stale)
                    continue;

                if (_captureFailed.TryGetValue(hWnd, out var failed) && failed > retryAfter)
                    continue;

                due.Add((hWnd, record, desktop == current));
            }

            _ledger.Flush();
            Log.Info($"sweep: {pictured} of {total} windows have a picture, {due.Count} due");

            if (due.Count == 0)
                return;

            var batch = due
                .OrderByDescending(d => d.Here)
                .ThenBy(d => d.Record.Pictured ?? DateTime.MinValue)
                .Take(8)
                .ToList();

            Task.Run(() =>
            {
                var results = new List<(IntPtr Handle, bool Ok)>();
                foreach (var (hWnd, record, _) in batch)
                    results.Add((hWnd, PictureStore.Capture(hWnd, record)));

                Dispatcher.BeginInvoke(() =>
                {
                    foreach (var (hWnd, ok) in results)
                    {
                        if (ok)
                            _captureFailed.Remove(hWnd);
                        else
                            _captureFailed[hWnd] = DateTime.UtcNow;
                    }
                });

                if (results.Any(r => r.Ok))
                    _ledger.MarkDirty();
            });
        }
        catch (Exception ex)
        {
            Log.Error("window sweep failed", ex);
        }
    }

    /// <summary>
    /// After a restart, once the apps have had time to reopen, say how many windows on the
    /// current desktop the record thinks belong elsewhere, with a click that opens sort mode.
    /// Nothing is moved. Shown once per boot; Roost restarting later in the day stays quiet.
    /// </summary>
    private void ScheduleRestartNotice()
    {
        if (!_config.RestartNotice || _ledger is null || !_ledger.HasHistoryFromEarlierBoot)
            return;

        if (_state.NoticedBoot == WindowLedger.BootTime)
            return;

        // Roost starts at logon, so "now" is the moment the restart happened. Three minutes
        // is enough for Chrome to restore eighty windows and Electron apps to come up.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ShowRestartNotice();
        };
        timer.Start();
    }

    private void ShowRestartNotice()
    {
        if (_ledger is null || _desktops is null || _tray is null || !_desktops.CanMoveWindows)
            return;

        try
        {
            _state.NoticedBoot = WindowLedger.BootTime;
            _state.Save();

            var current = _desktops.GetCurrentDesktopId(Native.GetForegroundWindow());
            if (current is null)
                return;

            var desktops = _desktops.List();
            var existing = desktops.Select(d => d.Id).ToHashSet();
            var name = desktops.FirstOrDefault(d => d.Id == current)?.DisplayName ?? "this desktop";

            Sweep(); // make sure every window on the pile has a record to match against

            var pile = _desktops.GroupWindowsByDesktop().TryGetValue(current.Value, out var list) ? list : [];
            var suggested = pile.Count(h => _ledger.Suggest(h, current.Value, existing, _ => "") is not null);

            Log.Info($"restart notice: {pile.Count} windows on \"{name}\", {suggested} with a suggestion");

            if (suggested == 0)
                return;

            var when = WindowLedger.BootTime.ToLocalTime().ToString("h:mm tt");

            _tray.ShowNotice(
                $"Restarted at {when}. {suggested} window{(suggested == 1 ? "" : "s")} on {name} probably " +
                $"belong{(suggested == 1 ? "s" : "")} on other desktops. Click to sort them.",
                () => Dispatcher.BeginInvoke(() =>
                    OpenPalette(PaletteWindow.Mode.SwitchDesktop, Native.GetForegroundWindow(), startInSort: true)));
        }
        catch (Exception ex)
        {
            Log.Error("restart notice failed", ex);
        }
    }

    // -----------------------------------------------------------------------
    // hotkeys
    // -----------------------------------------------------------------------

    private void RegisterHotkeys()
    {
        _hotkeys?.Dispose();
        _hotkeys = new HotkeyService();
        _hotkeys.Pressed += OnHotkey;

        var failures = new List<string>();

        void Bind(string chord, HotkeyAction action)
        {
            var error = _hotkeys!.Register(chord, action);
            if (error is not null)
                failures.Add(error);
        }

        Bind(_config.MoveWindowHotkey, HotkeyAction.MoveWindow);
        Bind(_config.SwitchDesktopHotkey, HotkeyAction.SwitchDesktop);
        Bind(_config.SendToLastCreatedHotkey, HotkeyAction.SendToLastCreated);

        if (failures.Count > 0)
            _tray?.ShowError(
                "Some hotkeys could not be registered, most likely because another app " +
                "already owns them. Edit the config file and reload. " + string.Join("; ", failures));
    }

    private void OnHotkey(HotkeyAction action)
    {
        if (_desktops is null || _tray is null)
            return;

        // Capture BEFORE anything of ours can take focus. Everything downstream works
        // from this HWND, never from "whatever is in front now".
        var captured = Native.GetForegroundWindow();

        Log.Info($"hotkey {action}, foreground 0x{captured:X} " +
                 $"\"{Native.GetWindowTitle(captured)}\" [{Native.GetWindowClass(captured)}]");

        switch (action)
        {
            case HotkeyAction.MoveWindow:
                // If there is nothing sensible to move (the desktop was focused, say),
                // open the same palette in go-there mode rather than refusing with an
                // error. The palette can do everything from there anyway, so a dead end
                // would just be rude.
                if (IsMovable(captured, out var why))
                {
                    OpenPalette(PaletteWindow.Mode.MoveWindow, captured);
                }
                else
                {
                    Log.Info($"nothing movable in the foreground ({why}), opening in go-there mode");
                    OpenPalette(PaletteWindow.Mode.SwitchDesktop, captured);
                }
                break;

            case HotkeyAction.SwitchDesktop:
                // No window is being moved, so an unusable foreground window is fine.
                OpenPalette(PaletteWindow.Mode.SwitchDesktop, captured);
                break;

            case HotkeyAction.SendToLastCreated:
                SendToLastCreated(captured);
                break;
        }
    }

    /// <summary>
    /// Whether the foreground window is something worth trying to move. Rejects the
    /// shell's own windows, since pressing the hotkey with the desktop or taskbar focused
    /// would otherwise try to move the shell and either fail confusingly or misbehave.
    ///
    /// <paramref name="reason"/> is a sentence fragment describing what it is instead
    /// ("the desktop itself"), for callers to compose into a message or a log line.
    /// </summary>
    private static bool IsMovable(IntPtr hWnd, out string? reason)
    {
        reason = null;

        if (hWnd == IntPtr.Zero)
        {
            reason = "no active window";
            return false;
        }

        if (hWnd == Native.GetShellWindow())
        {
            reason = "the desktop itself";
            return false;
        }

        // Our own windows: the help window in particular. Moving the palette's own app
        // between desktops is never what anyone meant.
        Native.GetWindowThreadProcessId(hWnd, out var owner);
        if (owner == (uint)Environment.ProcessId)
        {
            reason = "one of Roost's own windows";
            return false;
        }

        var cls = Native.GetWindowClass(hWnd);

        // Progman/WorkerW are the desktop, Shell_TrayWnd and friends are the taskbar,
        // and the XamlExplorerHost classes are Task View and the Alt-Tab switcher.
        string[] shellClasses =
        [
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "MultitaskingViewFrame", "XamlExplorerHostIslandWindow",
            "Windows.UI.Core.CoreWindow", "ForegroundStaging"
        ];

        if (shellClasses.Contains(cls, StringComparer.OrdinalIgnoreCase))
        {
            reason = $"a Windows shell window ({cls})";
            return false;
        }

        return true;
    }

    private void OpenPalette(PaletteWindow.Mode mode, IntPtr captured, bool startInSort = false)
    {
        // Pressing the hotkey again while the palette is up should dismiss it, not stack
        // a second one.
        if (_palette is not null)
        {
            _palette.Close();
            _palette = null;
            return;
        }

        _palette = new PaletteWindow(
            _desktops!, _config, _state, mode, captured, message => _tray!.ShowError(message),
            _ledger, startInSort);

        _palette.Closed += (_, _) => _palette = null;
        _palette.ShowPalette();
    }

    private void SendToLastCreated(IntPtr captured)
    {
        if (!IsMovable(captured, out var why))
        {
            _tray!.ShowError($"Nothing to move: the active window is {why}.");
            return;
        }

        var target = _state.LastCreatedDesktop;

        if (target is null)
        {
            _tray!.ShowError(
                $"No desktop has been created yet. Use {_config.MoveWindowHotkey} and type a " +
                "name to create one, then this shortcut sends further windows to it.");
            return;
        }

        // The desktop may have been closed since we recorded it.
        if (_desktops!.List().All(d => d.Id != target))
        {
            _tray!.ShowError("The last desktop you created no longer exists.");
            _state.LastCreatedDesktop = null;
            _state.Save();
            return;
        }

        if (_desktops.MoveWindow(captured, target.Value, _config.FollowWindowAfterMove, out var error))
            _state.RecordDestination(target.Value, _config.RecentDestinationCount);
        else
            _tray!.ShowError(error ?? "Could not move the window.");
    }

    // -----------------------------------------------------------------------
    // startup retry
    // -----------------------------------------------------------------------

    private void ScheduleRetry(int attempt = 0)
    {
        const int maxAttempts = 10;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _desktops?.Dispose();
            _desktops = new DesktopService();

            if (_desktops.CanMoveWindows)
            {
                Log.Info($"desktop interfaces available after {attempt + 1} retries");
                _tray?.SetStatus($"{_desktops.List().Count} desktops");
            }
            else if (attempt + 1 < maxAttempts)
            {
                Log.Warn($"retry {attempt + 1}/{maxAttempts}: still unavailable: {_desktops.Unavailable}");
                ScheduleRetry(attempt + 1);
            }
            else
            {
                Log.Error($"desktop interfaces still unavailable after {maxAttempts} retries: {_desktops.Unavailable}");
                _tray?.ShowError(
                    $"Roost cannot move windows on this Windows build. {_desktops.Unavailable} " +
                    "Listing and switching may still work. See the log for details.");
            }
        };
        timer.Start();
    }

    // -----------------------------------------------------------------------
    // lifecycle
    // -----------------------------------------------------------------------

    /// <summary>
    /// Opens the help window, or brings the existing one forward. Built fresh each time so
    /// it reflects the current config after a reload.
    /// </summary>
    private void ShowHelp()
    {
        if (_help is not null)
        {
            _help.Activate();
            return;
        }

        _help = new HelpWindow(_config, _desktops!);
        _help.Closed += (_, _) => _help = null;
        _help.Show();
        _help.Activate();
    }

    private void Reload()
    {
        Log.Info("reloading config");

        _config = Config.Load();
        RegisterHotkeys();

        _tray?.SetStatus(_desktops?.CanMoveWindows == true
            ? $"{_desktops.List().Count} desktops"
            : "moving windows unavailable");

        _tray?.ShowError("Config reloaded.");
    }

    // -----------------------------------------------------------------------
    // recovering from a graphics driver reset
    // -----------------------------------------------------------------------

    /// <summary>WPF's UCEERR_RENDERTHREADFAILURE. See NOTES, "Graphics driver resets".</summary>
    private const int RenderThreadFailure = unchecked((int)0x88980406);

    /// <summary>Set once a restart is under way, so the burst of identical exceptions that
    /// follows the first one (six inside a millisecond, in the log that found this) does
    /// not start six replacements.</summary>
    private bool _restarting;

    /// <summary>Path of the replacement process to start from <see cref="OnExit"/>, after
    /// the single-instance lock is released. Null on a normal exit.</summary>
    private string? _restartWith;

    private static bool IsRenderThreadFailure(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException { HResult: RenderThreadFailure };

    /// <summary>
    /// When the graphics driver resets, WPF's render thread dies with it and never comes
    /// back: every later attempt to draw throws the same exception, so the palette is gone
    /// until the process restarts. Nothing in-process recovers it. So restart: shut down
    /// normally (which releases the hotkeys, the tray icon and the single-instance lock),
    /// then start a fresh copy of this exe. A child of an elevated process is elevated, so
    /// the replacement keeps the logon task's rights without going through the task.
    /// </summary>
    private void RestartAfterRenderFailure(Exception ex)
    {
        if (_restarting)
            return;

        // A driver that keeps failing would otherwise restart Roost in a tight loop. A copy
        // that has not been up for a minute reports the error instead, and stays broken in
        // the visible way rather than flickering the tray icon forever.
        var uptime = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
        if (uptime < TimeSpan.FromMinutes(1))
        {
            Log.Error($"render thread failed {uptime.TotalSeconds:F0}s after start, not restarting again", ex);
            _tray?.ShowError("Roost can't draw its window. The graphics driver may need a reboot.");
            return;
        }

        _restarting = true;
        _restartWith = Environment.ProcessPath;
        Log.Error("render thread failed (graphics driver reset?), restarting", ex);
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("shutting down");

        _sweep?.Stop();
        _arrival?.Stop();
        _desktopWatch?.Stop();
        if (_foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(_foregroundHook);
        if (_minimizeHook != IntPtr.Zero) Native.UnhookWinEvent(_minimizeHook);
        _ledger?.Flush();

        _hotkeys?.Dispose();
        _tray?.Dispose();
        _desktops?.Dispose();

        _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();

        if (_restartWith is not null)
        {
            try
            {
                var child = System.Diagnostics.Process.Start(_restartWith);
                Log.Info($"started replacement, pid {child?.Id}");
            }
            catch (Exception ex)
            {
                Log.Error("could not start the replacement", ex);
            }
        }

        base.OnExit(e);
    }
}
