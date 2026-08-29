using Roost.Interop;

namespace Roost.App;

/// <summary>
/// The app's single entry point for desktop operations. Combines the three tiers:
/// registry reads for the list and names, the documented API for reading a window's
/// desktop, and the undocumented interfaces for everything that mutates.
/// </summary>
public sealed class DesktopService : IDisposable
{
    private readonly VirtualDesktops _documented;
    private readonly VirtualDesktopsInternal _internal;

    /// <summary>
    /// False when this Windows build does not expose the interfaces we need. Moving
    /// windows is impossible in that state, so the app says so at startup rather than
    /// failing silently on each attempt.
    /// </summary>
    public bool CanMoveWindows { get; }

    /// <summary>Human-readable reason when <see cref="CanMoveWindows"/> is false.</summary>
    public string? Unavailable { get; }

    public DesktopService()
    {
        _documented = new VirtualDesktops();
        _internal = new VirtualDesktopsInternal();

        if (!_internal.Available)
        {
            Unavailable = _internal.UnavailableReason ?? "unknown reason";
            Log.Error($"undocumented interfaces unavailable: {Unavailable}");
            return;
        }

        // Vtable sanity gate, same check the spike uses. GetCount is slot 1 in every
        // published version, so it is safe to call before trusting the rest. If it
        // disagrees with the registry, the interface layout is wrong for this build and
        // every later call would jump to the wrong function.
        var registryCount = DesktopRegistry.List().Count;
        var op = _internal.TryGetCount(out var shellCount);

        if (!op.Ok)
        {
            Unavailable = $"GetCount failed: {op.Describe()}";
            Log.Error(Unavailable);
            return;
        }

        if (shellCount != registryCount)
        {
            Unavailable = $"interface layout looks wrong for this Windows build " +
                          $"(shell reports {shellCount} desktops, registry reports {registryCount}). " +
                          $"Moving windows is disabled. Run the spike for details.";
            Log.Error(Unavailable);
            return;
        }

        CanMoveWindows = true;
        Log.Info($"desktop service ready, {shellCount} desktops, interfaces verified");
    }

    /// <summary>All desktops in display order, names resolved.</summary>
    public IReadOnlyList<VirtualDesktopInfo> List() => DesktopRegistry.List();

    /// <summary>
    /// The desktop currently on screen. Asks the shell first, then falls back to
    /// reading it off a window we know is visible, then to the registry hint.
    /// </summary>
    public Guid? GetCurrentDesktopId(IntPtr referenceWindow = default)
    {
        if (_internal.Available && _internal.TryGetCurrentDesktop(out var fromShell).Ok)
            return fromShell;

        if (referenceWindow != IntPtr.Zero
            && _documented.TryGetDesktopId(referenceWindow, out var fromWindow).Ok)
            return fromWindow;

        return DesktopRegistry.GetCurrentHint();
    }

    /// <summary>Which desktop a specific window is on. Documented API, works cross-process.</summary>
    public Guid? GetWindowDesktopId(IntPtr hWnd) =>
        _documented.TryGetDesktopId(hWnd, out var id).Ok ? id : null;

    /// <summary>
    /// Moves a window to a desktop, optionally switching to follow it.
    /// </summary>
    public bool MoveWindow(IntPtr hWnd, Guid targetDesktop, bool follow, out string? error)
    {
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var title = Native.GetWindowTitle(hWnd);

        // A window set to "show on all desktops" silently ignores a move, which looks
        // like the tool is broken. Check first and say what actually happened.
        if (_internal.TryCanMoveWindow(hWnd, out var canMove).Ok && !canMove)
        {
            error = $"Windows will not move \"{Truncate(title)}\". It is probably pinned " +
                    $"to all desktops, or is a system window.";
            Log.Warn($"move refused by shell: \"{title}\"");
            return false;
        }

        var move = _internal.TryMoveWindow(hWnd, targetDesktop);
        if (!move.Ok)
        {
            error = $"Could not move \"{Truncate(title)}\": {move.Describe()}"
                    + (Log.IsElevated() ? "" : ". If that window is running as administrator, " +
                                               "this app has to be elevated too.");
            Log.Error($"move failed for \"{title}\" -> {targetDesktop:B}: {move.Describe()}");
            return false;
        }

        Log.Info($"moved \"{title}\" -> {targetDesktop:B}");

        if (!follow)
            return true;

        if (!SwitchTo(targetDesktop, out var switchError))
        {
            // The move worked, so this is a partial success, not a failure.
            error = $"Moved the window, but could not switch to the destination: {switchError}";
            return false;
        }

        // Bring the window we just moved to the front on its new desktop, so the user
        // lands with it focused rather than behind whatever was already there.
        VirtualDesktops.ActivateWindow(hWnd);
        return true;
    }

    public bool SwitchTo(Guid desktopId, out string? error)
    {
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var op = _internal.TrySwitchTo(desktopId);
        if (!op.Ok)
        {
            error = $"Could not switch desktops: {op.Describe()}";
            Log.Error(error);
            return false;
        }

        Log.Info($"switched to {desktopId:B}");

        AnchorOn(desktopId);
        HoldSwitch(desktopId);

        return true;
    }

    /// <summary>
    /// Claims the foreground on the destination, or the switch can be silently undone.
    ///
    /// SwitchDesktop leaves the previously focused window still holding the foreground,
    /// even though it lives on the desktop we just left. Well-behaved Win32 windows sit
    /// there quietly, but a UWP window (hosted by ApplicationFrameHost) asynchronously
    /// re-activates itself a moment later, and activating a window on another desktop
    /// makes Windows switch back to it. The result was a switch that appeared to do
    /// nothing whenever the active window was something like Settings, while working fine
    /// from Notepad.
    ///
    /// Activating a window that is already on the destination moves the foreground off the
    /// stale window, so the late re-activation becomes a foreground steal by a background
    /// app, which Windows refuses.
    /// </summary>
    private void AnchorOn(Guid desktopId)
    {
        var landing = TopWindowOn(desktopId);

        if (landing != IntPtr.Zero)
        {
            VirtualDesktops.ActivateWindow(landing);
            Log.Info($"focused \"{Truncate(Native.GetWindowTitle(landing))}\" on the destination");
            return;
        }

        // An empty desktop needs an anchor MORE than a busy one, not less, which is the
        // opposite of what this used to assume ("nothing is holding the foreground that we
        // care about"). Something is: the window that was focused when the hotkey fired,
        // which lives on the desktop we just left. The caller closes its palette a moment
        // later, Windows restores activation to that window, and the view snaps straight
        // back — a switch that succeeds and is undone inside the same second, leaving a log
        // saying it worked and a screen saying it did not.
        //
        // It bit hardest on the one desktop that is guaranteed to be empty, the one you
        // have just created, so "type a name, Enter" appeared to create a desktop and then
        // refuse to go there.
        //
        // The shell window belongs to no single virtual desktop, so handing it the
        // foreground gets the stale window out of the way without dragging the view
        // anywhere. It is only half an answer, though: Windows refuses the activation often
        // enough that the switch still came back undone about half the time in testing,
        // which is why HoldSwitch exists.
        var shell = Native.GetShellWindow();

        if (shell == IntPtr.Zero)
        {
            Log.Warn("destination is empty and there is no shell window to anchor on");
            return;
        }

        var took = VirtualDesktops.ActivateWindow(shell);
        Log.Info($"destination is empty, anchored on the shell window (accepted={took})");
    }

    /// <summary>How often to check that a switch has stuck, and how many times.</summary>
    private static readonly TimeSpan DriftInterval = TimeSpan.FromMilliseconds(120);
    private const int DriftChecks = 6;

    /// <summary>
    /// Watches the view for about three quarters of a second after a switch and puts it
    /// back if something drags it away.
    ///
    /// <see cref="AnchorOn"/> is the real fix and handles the common case, but it depends
    /// on winning a foreground handover that Windows is entitled to refuse, and on an empty
    /// destination there is no window of the destination's own to hand it to. When it
    /// loses, the desktop we left takes the view back within a couple of frames of the
    /// palette closing. Nothing after that point is watching, so the user is simply left on
    /// the wrong desktop with a log line claiming success.
    ///
    /// So verify instead of trusting. The timer outlives the palette (it belongs to the
    /// application dispatcher, not the window), and each tick either finds us where we
    /// asked to be and does nothing, or switches back and says so in the log. Bounded, so a
    /// desktop that genuinely refuses to hold cannot turn into a fight.
    ///
    /// The window is short on purpose: long enough to cover an activation restore, short
    /// enough that a deliberate Win+Ctrl+arrow a moment later is not yanked back.
    /// </summary>
    private void HoldSwitch(Guid desktopId)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        if (dispatcher is null)
            return;

        var checks = 0;

        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background, dispatcher)
        {
            Interval = DriftInterval
        };

        timer.Tick += (_, _) =>
        {
            if (++checks > DriftChecks)
            {
                timer.Stop();
                return;
            }

            if (GetCurrentDesktopId() == desktopId)
                return;

            Log.Warn($"the view left {desktopId:B} on its own, going back (check {checks})");

            var again = _internal.TrySwitchTo(desktopId);

            if (again.Ok)
                AnchorOn(desktopId);
            else
                timer.Stop();
        };

        timer.Start();
    }

    /// <summary>
    /// Goes to the desktop containing <paramref name="hWnd"/> and focuses that exact
    /// window. The desktop is read again at commit time because a search result can move
    /// while the palette is open.
    /// </summary>
    public bool FocusWindow(IntPtr hWnd, out Guid desktopId, out string? error)
    {
        desktopId = Guid.Empty;
        error = null;

        if (!Native.IsWindow(hWnd) || Native.GetWindowTitle(hWnd).Length == 0)
        {
            error = "That window closed before it could be opened.";
            return false;
        }

        var actual = GetWindowDesktopId(hWnd);

        if (actual is null)
        {
            error = "Windows no longer reports which desktop contains that window.";
            return false;
        }

        desktopId = actual.Value;

        if (GetCurrentDesktopId() != desktopId && !SwitchTo(desktopId, out error))
            return false;

        Native.RestoreIfMinimized(hWnd);

        if (!VirtualDesktops.ActivateWindow(hWnd))
        {
            error = $"Reached the desktop, but Windows would not focus \"{Truncate(Native.GetWindowTitle(hWnd))}\".";
            Log.Warn(error);
            return false;
        }

        Log.Info($"focused search result \"{Truncate(Native.GetWindowTitle(hWnd))}\" on {desktopId:B}");
        return true;
    }

    /// <summary>
    /// The frontmost ordinary window on a given desktop, or zero if it has none.
    /// EnumWindows walks top-level windows in Z-order, front to back, so the first match
    /// is the one the user would consider "on top". <paramref name="exclude"/> skips a
    /// specific window, used to ignore one we have just moved away whose recorded desktop
    /// may not have caught up yet.
    ///
    /// <paramref name="skipGhosts"/> drops windows the shell has cloaked. That is only
    /// meaningful when <paramref name="desktopId"/> is the current desktop: a cloaked
    /// window there is a ghost (a suspended UWP app), not something on screen, so it is a
    /// poor thing to hand the foreground to. Off the current desktop every window is
    /// cloaked, so callers targeting another desktop must leave this false or find nothing.
    /// </summary>
    private IntPtr TopWindowOn(Guid desktopId, IntPtr exclude = default, bool skipGhosts = false)
    {
        var shell = Native.GetShellWindow();

        foreach (var hWnd in Native.GetTopLevelWindows())
        {
            if (hWnd == shell || hWnd == exclude)
                continue;

            if (skipGhosts && Native.IsCloaked(hWnd) != 0)
                continue;

            if (_documented.TryGetDesktopId(hWnd, out var id).Ok && id == desktopId)
                return hWnd;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Pins the foreground to <paramref name="desktopId"/> after a move-and-stay, so the
    /// view does not follow the window that was just moved off it.
    ///
    /// When the palette closes, Windows restores activation to whatever was focused when
    /// it opened - the captured window. After that window has been moved to another
    /// desktop, restoring it drags the view along, because activating a window that lives
    /// elsewhere switches Windows to it. That is the same mechanism <see cref="SwitchTo"/>
    /// defends against, only here the goal is to stay rather than to go. Claiming the
    /// foreground on a window still on this desktop leaves the close nothing to pull us
    /// away with. Only effective while the caller still owns the foreground, which is why
    /// the palette does this before it closes.
    ///
    /// <paramref name="exclude"/> is the just-moved window, skipped in case its recorded
    /// desktop has not updated. Falls back to the shell (desktop) window when nothing else
    /// remains here, which still anchors the view to this desktop.
    /// </summary>
    public void HoldForegroundOn(Guid desktopId, IntPtr exclude = default)
    {
        // Ghosts skipped: this always runs on the desktop we are staying on, so a cloaked
        // window here is a suspended app, not a real anchor. Handing it the foreground
        // might not hold, which would let the close-restore drag us away after all. Better
        // to fall through to the shell window than trust a ghost.
        var anchor = TopWindowOn(desktopId, exclude, skipGhosts: true);

        if (anchor == IntPtr.Zero)
            anchor = Native.GetShellWindow();

        if (anchor == IntPtr.Zero)
            return;

        VirtualDesktops.ActivateWindow(anchor);
        Log.Info($"held the view on the source desktop via \"{Truncate(Native.GetWindowTitle(anchor))}\"");
    }

    /// <summary>
    /// Creates a desktop, names it, and optionally positions it right after the
    /// current one instead of at the far right.
    /// </summary>
    public bool CreateDesktop(
        string name, bool insertAfterCurrent, out Guid desktopId, out string? error)
    {
        desktopId = Guid.Empty;
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var currentId = GetCurrentDesktopId();
        var currentIndex = currentId is null
            ? -1
            : List().FirstOrDefault(d => d.Id == currentId)?.Index ?? -1;

        var create = _internal.TryCreateDesktop(out desktopId);
        if (!create.Ok)
        {
            error = $"Could not create a desktop: {create.Describe()}";
            Log.Error(error);
            return false;
        }

        Log.Info($"created desktop {desktopId:B}");

        // Naming and positioning are both best-effort refinements of a desktop that
        // already exists. Neither failing should turn this into an error, because the
        // user's window still has somewhere to go.
        if (!string.IsNullOrWhiteSpace(name))
        {
            var named = _internal.TrySetName(desktopId, name);

            if (!named.Ok)
            {
                Log.Warn($"shell rename failed ({named.Describe()}), falling back to registry");
                try
                {
                    DesktopRegistry.SetName(desktopId, name);
                }
                catch (Exception ex)
                {
                    Log.Error($"registry rename also failed for {desktopId:B}", ex);
                }
            }
            else
            {
                Log.Info($"named desktop {desktopId:B} \"{name}\"");
            }
        }

        if (insertAfterCurrent && currentIndex >= 0)
        {
            var targetIndex = currentIndex + 1;
            var reorder = _internal.TryReorderDesktop(desktopId, targetIndex);

            if (reorder.Ok)
                Log.Info($"positioned desktop {desktopId:B} at index {targetIndex}");
            else
                Log.Warn($"could not reposition new desktop, leaving it at the end: {reorder.Describe()}");
        }

        return true;
    }

    /// <summary>
    /// Every user window grouped by the desktop it lives on.
    ///
    /// One enumeration plus one documented API call per window, so it is cheap enough to
    /// run each time the palette opens rather than being cached and going stale. Desktops
    /// with no windows are absent from the dictionary.
    ///
    /// The cloaking rule is the subtle part. Windows cloaks every window on a desktop
    /// other than the current one, so cloaking cannot mean "ignore this". What it does
    /// mean, when the window is on the CURRENT desktop, is that the window is a ghost:
    /// a suspended UWP app or similar, which Task View and Alt-Tab both hide. Those are
    /// the ones to drop.
    /// </summary>
    public Dictionary<Guid, List<IntPtr>> GroupWindowsByDesktop()
    {
        var grouped = new Dictionary<Guid, List<IntPtr>>();
        var current = GetCurrentDesktopId();

        foreach (var hWnd in Native.GetUserWindows())
        {
            if (!_documented.TryGetDesktopId(hWnd, out var id).Ok)
                continue;

            if (id == current && Native.IsCloaked(hWnd) != 0)
                continue;

            if (!grouped.TryGetValue(id, out var list))
                grouped[id] = list = [];

            list.Add(hWnd);
        }

        return grouped;
    }

    /// <summary>Window counts per desktop, derived from <see cref="GroupWindowsByDesktop"/>.</summary>
    public Dictionary<Guid, int> CountWindowsByDesktop() =>
        GroupWindowsByDesktop().ToDictionary(kv => kv.Key, kv => kv.Value.Count);

    /// <summary>Renames a desktop, keeping Task View in sync.</summary>
    public bool RenameDesktop(Guid desktopId, string name, out string? error)
    {
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var op = _internal.TrySetName(desktopId, name);

        if (op.Ok)
        {
            Log.Info($"renamed {desktopId:B} to \"{name}\"");

            // Belt and braces: the shell call writes the registry itself, but if it ever
            // stops doing so the name would silently revert on restart.
            try
            {
                DesktopRegistry.SetName(desktopId, name);
            }
            catch (Exception ex)
            {
                Log.Warn($"shell rename succeeded but the registry write did not: {ex.Message}");
            }

            return true;
        }

        // Fall back to the registry, which is the tier that survives Windows updates.
        Log.Warn($"shell rename failed ({op.Describe()}), trying the registry");

        try
        {
            DesktopRegistry.SetName(desktopId, name);
            Log.Info($"renamed {desktopId:B} to \"{name}\" via the registry");
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not rename the desktop: {ex.Message}";
            Log.Error(error);
            return false;
        }
    }

    /// <summary>
    /// Moves a desktop to a new position. <paramref name="newIndex"/> is zero-based and
    /// clamped, so callers can pass current+1 or current-1 without checking the ends.
    /// </summary>
    public bool ReorderDesktop(Guid desktopId, int newIndex, out string? error)
    {
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var all = List();
        var clamped = Math.Clamp(newIndex, 0, Math.Max(all.Count - 1, 0));

        var op = _internal.TryReorderDesktop(desktopId, clamped);

        if (op.Ok)
        {
            Log.Info($"moved desktop {desktopId:B} to position {clamped + 1}");
            return true;
        }

        error = $"Could not reorder the desktop: {op.Describe()}";
        Log.Error(error);
        return false;
    }

    /// <summary>
    /// Deletes a desktop, relocating any windows on it to <paramref name="fallbackId"/>
    /// rather than closing them. Pass null to let it pick the neighbouring desktop, which
    /// is what Windows itself does for Win+Ctrl+F4.
    /// </summary>
    public bool DeleteDesktop(Guid desktopId, Guid? fallbackId, out string? error)
    {
        error = null;

        if (!CanMoveWindows)
        {
            error = Unavailable;
            return false;
        }

        var all = List();

        if (all.Count <= 1)
        {
            error = "This is the only desktop, so it cannot be deleted.";
            return false;
        }

        var target = all.FirstOrDefault(d => d.Id == desktopId);

        if (target is null)
        {
            error = "That desktop no longer exists.";
            return false;
        }

        // Caller's choice if given, otherwise the desktop to the left (or to the right when
        // deleting the first one). Either way the fallback is explicit, so the destination
        // is predictable rather than whatever the shell would have picked.
        var fallback = fallbackId is { } chosen && all.Any(d => d.Id == chosen)
            ? all.First(d => d.Id == chosen)
            : all[target.Index > 0 ? target.Index - 1 : 1];

        if (fallback.Id == desktopId)
        {
            error = "The windows cannot be moved to the desktop being deleted.";
            return false;
        }

        var op = _internal.TryRemoveDesktop(desktopId, fallback.Id);

        if (op.Ok)
        {
            Log.Info($"deleted desktop \"{target.DisplayName}\", " +
                     $"windows relocated to \"{fallback.DisplayName}\"");
            return true;
        }

        error = $"Could not delete the desktop: {op.Describe()}";
        Log.Error(error);
        return false;
    }

    /// <summary>The desktop windows would land on if the given one were deleted.</summary>
    public VirtualDesktopInfo? FallbackFor(Guid desktopId)
    {
        var all = List();
        var target = all.FirstOrDefault(d => d.Id == desktopId);

        if (target is null || all.Count <= 1)
            return null;

        return all[target.Index > 0 ? target.Index - 1 : 1];
    }

    private static string Truncate(string s, int max = 40) =>
        string.IsNullOrEmpty(s) ? "(untitled window)"
        : s.Length <= max ? s
        : s[..(max - 1)] + "…";

    public void Dispose()
    {
        _internal.Dispose();
        _documented.Dispose();
    }
}
