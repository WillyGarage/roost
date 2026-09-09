using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Roost.Interop;

namespace Roost.App;

/// <summary>
/// One window as Roost last saw it. Everything a window can be recognised by after its
/// handle has stopped meaning anything, which is what a reboot does to every handle.
/// </summary>
public sealed class WindowRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The HWND, valid only for the boot recorded in <see cref="Boot"/>.</summary>
    public long Handle { get; set; }

    /// <summary>Boot the handle belongs to. Records from an earlier boot are history.</summary>
    public DateTime Boot { get; set; }

    public string ProcessName { get; set; } = "";
    public string? ExePath { get; set; }
    public string ClassName { get; set; } = "";
    public string AppName { get; set; } = "";

    /// <summary>The title as displayed in the palette: app suffix trimmed.</summary>
    public string Title { get; set; } = "";

    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public bool Minimized { get; set; }

    public Guid? Desktop { get; set; }

    public DateTime LastSeen { get; set; }

    /// <summary>When the picture on disk was taken, or null when there is none.</summary>
    public DateTime? Pictured { get; set; }
}

/// <summary>
/// Where a window probably belongs, and how sure the record is about it.
/// </summary>
public sealed record Suggestion(
    Guid Desktop,
    string Why,
    bool Guess,
    IReadOnlyList<Guid> Alternatives);

/// <summary>
/// Roost's memory of windows: which desktop each one lived on and what it looked like.
///
/// Two jobs. First, "Sort this desktop" needs somewhere to get its suggestions from, and
/// the only honest source is where the same window was last seen. Second, Windows has no
/// picture of a minimized window and refuses to give one to anyone (Alt-Tab gets its
/// thumbnails through private interfaces), so the only way to show one is to have taken it
/// earlier, while the window was still drawn.
///
/// Identity across a reboot is by process name plus displayed title, disambiguated by
/// where the window sat on screen. There is no better handle: Chrome, Slack, Obsidian and
/// VS Code all share one window class, and titles are what a person recognises anyway.
/// Matching is scored, never assumed, and the palette shows the reasoning next to every
/// suggestion so a wrong one is visible before Enter rather than after.
///
/// The record is refreshed from every palette open and from the foreground-change hook,
/// saved lazily, and pruned of anything not seen for two weeks.
/// </summary>
public sealed class WindowLedger
{
    private static string FilePath { get; } = Path.Combine(Config.Directory, "windows.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>
    /// When this Windows session started, to the minute. Decided once per process so a
    /// sleep or a slow tick cannot make one session look like two. Everything recorded under
    /// a different boot is "before the restart".
    /// </summary>
    public static DateTime BootTime { get; } = RoundToMinute(
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));

    private readonly List<WindowRecord> _records;
    private readonly Dictionary<IntPtr, WindowRecord> _live = new();
    private bool _dirty;

    private WindowLedger(List<WindowRecord> records)
    {
        _records = records;

        foreach (var r in records.Where(r => r.Boot == BootTime))
            _live[(IntPtr)r.Handle] = r;
    }

    public static WindowLedger Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var records = JsonSerializer.Deserialize<List<WindowRecord>>(File.ReadAllText(FilePath), Options);
                if (records is not null)
                    return new WindowLedger(records);
            }
        }
        catch (Exception ex)
        {
            Log.Error("windows.json could not be read, starting fresh", ex);
        }

        return new WindowLedger([]);
    }

    /// <summary>True when the record holds windows from an earlier boot than this one.</summary>
    public bool HasHistoryFromEarlierBoot => _records.Any(r => r.Boot != BootTime);

    /// <summary>The most recent boot recorded before this one, if any.</summary>
    public DateTime? PreviousBoot => _records
        .Where(r => r.Boot != BootTime)
        .Select(r => r.Boot)
        .DefaultIfEmpty()
        .Max() is var b && b != default ? b : null;

    public int Count => _records.Count;

    // -----------------------------------------------------------------------
    // recording
    // -----------------------------------------------------------------------

    /// <summary>The live record for a window, if it has been seen this session.</summary>
    public WindowRecord? Of(IntPtr hWnd) => _live.TryGetValue(hWnd, out var r) ? r : null;

    /// <summary>
    /// Brings one window's record up to date. Cheap enough to call for every window on every
    /// palette open: one desktop lookup, one title read, one rect.
    /// </summary>
    public WindowRecord Touch(IntPtr hWnd, Guid? desktop, WindowFaces.Face face, string cleanTitle)
    {
        if (!_live.TryGetValue(hWnd, out var r))
        {
            r = new WindowRecord { Handle = hWnd.ToInt64(), Boot = BootTime };
            _records.Add(r);
            _live[hWnd] = r;
            _dirty = true;
        }

        Native.GetWindowRect(hWnd, out var rect);
        var minimized = Native.IsIconic(hWnd);

        // A minimized window reports a rect at -32000,-32000. Keep the last real one: it is
        // the position the window comes back to, and the position is half of what tells two
        // same-titled Chrome windows apart after a restart.
        var changed =
            r.ProcessName != face.ProcessName || r.Title != cleanTitle || r.Desktop != desktop
            || r.Minimized != minimized
            || (!minimized && (r.Left != rect.Left || r.Top != rect.Top || r.Width != rect.Width || r.Height != rect.Height));

        r.ProcessName = face.ProcessName;
        r.AppName = face.AppName;
        r.ExePath ??= face.ExePath;
        r.ClassName = Native.GetWindowClass(hWnd);
        r.Title = cleanTitle;
        r.Desktop = desktop;
        r.Minimized = minimized;

        if (!minimized && rect.Width > 0)
        {
            r.Left = rect.Left;
            r.Top = rect.Top;
            r.Width = rect.Width;
            r.Height = rect.Height;
        }

        r.LastSeen = DateTime.UtcNow;

        if (changed)
            _dirty = true;

        return r;
    }

    /// <summary>For callers that changed a record directly (a picture taken, a move made).</summary>
    public void MarkDirty() => _dirty = true;

    /// <summary>Writes the file if anything changed since the last write.</summary>
    public void Flush()
    {
        if (!_dirty)
            return;

        Prune();

        try
        {
            Directory.CreateDirectory(Config.Directory);

            // Picture workers set Pictured on records from other threads; serialising while
            // one of them writes is the one cross-thread touch this class has.
            string json;
            lock (PictureStore.Gate)
                json = JsonSerializer.Serialize(_records, Options);

            File.WriteAllText(FilePath, json);
            _dirty = false;
        }
        catch (Exception ex)
        {
            Log.Error("could not save windows.json", ex);
        }
    }

    /// <summary>
    /// Forgets what nobody will ask about again: windows not seen for two weeks, and
    /// duplicate history for the same app and title beyond the newest few. A machine with
    /// a hundred windows and a restart a week produces a few hundred records, so the cap is
    /// a safety net rather than a budget.
    /// </summary>
    private void Prune()
    {
        var cutoff = DateTime.UtcNow.AddDays(-14);
        var removed = _records.RemoveAll(r => r.LastSeen < cutoff && r.Boot != BootTime);

        // Keep at most six history records per app+title, newest first. More than that is
        // noise: the suggestion engine only needs to know which desktops a title has lived
        // on and where on screen it sat.
        foreach (var group in _records.Where(r => r.Boot != BootTime).GroupBy(Key).ToList())
        {
            foreach (var stale in group.OrderByDescending(r => r.LastSeen).Skip(6))
            {
                _records.Remove(stale);
                removed++;
            }
        }

        if (_records.Count > 2000)
        {
            var extra = _records.Where(r => r.Boot != BootTime).OrderBy(r => r.LastSeen)
                .Take(_records.Count - 2000).ToList();
            foreach (var r in extra)
                _records.Remove(r);
            removed += extra.Count;
        }

        if (removed > 0)
            PictureStore.DeleteExcept(_records.Select(r => r.Id));
    }

    // -----------------------------------------------------------------------
    // suggestions
    // -----------------------------------------------------------------------

    private static readonly Regex LeadingCounter = new(@"^\(\d+\)\s*", RegexOptions.Compiled);

    /// <summary>
    /// What two records must share to be "the same window". Process name and title, with the
    /// unread-count prefix Chrome and Slack put on titles removed, because "(3) Inbox" and
    /// "(7) Inbox" are one window on two different mornings.
    /// </summary>
    private static string Key(WindowRecord r) =>
        r.ProcessName.ToLowerInvariant() + "|" + LeadingCounter.Replace(r.Title, "").Trim().ToLowerInvariant();

    /// <summary>
    /// Where a window on <paramref name="current"/> probably belongs, or null when the
    /// record gives no reason to move it.
    ///
    /// Sources, in order of trust: the same app and title seen on exactly one other desktop
    /// (plain suggestion); seen on several (a guess, picked by which one had the window in
    /// the same place on screen, since Chrome and most apps restore their window bounds); a
    /// live twin, i.e. another window with the same app and title currently sitting on
    /// another desktop (a guess). A title that has only ever lived on the current desktop
    /// gets nothing: that is what "always on Comm" looks like.
    /// </summary>
    public Suggestion? Suggest(IntPtr hWnd, Guid current, ISet<Guid> existingDesktops, Func<Guid, string> nameOf)
    {
        if (!_live.TryGetValue(hWnd, out var me))
            return null;

        var key = Key(me);

        // History: the same window under an earlier handle. Anything from this boot with a
        // handle that no longer exists counts too (closed and reopened).
        var history = _records
            .Where(r => r != me && Key(r) == key && r.Desktop is { } d && existingDesktops.Contains(d))
            .Where(r => r.Boot != BootTime || !Native.IsWindow((IntPtr)r.Handle))
            .ToList();

        var elsewhere = history.Where(r => r.Desktop != current).ToList();
        var here = history.Count(r => r.Desktop == current);

        if (elsewhere.Count > 0)
        {
            var groups = elsewhere
                .GroupBy(r => r.Desktop!.Value)
                .Select(g => new
                {
                    Desktop = g.Key,
                    Count = g.Count(),
                    Newest = g.Max(r => r.LastSeen),
                    Distance = g.Min(r => Distance(r, me)),
                    FromEarlierBoot = g.Any(r => r.Boot != BootTime)
                })
                .OrderBy(g => g.Distance)
                .ThenByDescending(g => g.Newest)
                .ToList();

            var best = groups[0];
            var alternatives = groups.Skip(1).Select(g => g.Desktop).ToList();

            if (groups.Count == 1 && here == 0)
                return new Suggestion(best.Desktop,
                    best.FromEarlierBoot ? "was there before the restart" : "last seen there",
                    Guess: false, alternatives);

            // Ambiguous: it has lived in more than one place. Say what the other place was.
            var other = here > 0 && groups.Count == 1 ? "here" : nameOf(alternatives.FirstOrDefault(best.Desktop));
            var lookalikes = elsewhere.Count + here;
            var why = $"or {other}" + (lookalikes > 1 ? $"  ·  {lookalikes} looked like this" : "");

            return new Suggestion(best.Desktop, why, Guess: true, alternatives);
        }

        if (here > 0)
            return null; // only ever lived here

        // No history at all. A live twin elsewhere is a hint, not a record.
        var twin = _live.Values
            .Where(r => r != me && Key(r) == key && r.Desktop is { } d && d != current && existingDesktops.Contains(d))
            .Where(r => Native.IsWindow((IntPtr)r.Handle))
            .OrderBy(r => Distance(r, me))
            .FirstOrDefault();

        if (twin?.Desktop is { } twinDesktop)
            return new Suggestion(twinDesktop, "a twin of it is there", Guess: true, []);

        return null;
    }

    /// <summary>Whether the record has ever seen this window (by app and title) on the given desktop.</summary>
    public bool HasLivedOn(IntPtr hWnd, Guid desktop)
    {
        if (!_live.TryGetValue(hWnd, out var me))
            return false;

        var key = Key(me);
        return _records.Any(r => r != me && Key(r) == key && r.Desktop == desktop);
    }

    private static double Distance(WindowRecord a, WindowRecord b)
    {
        var dx = a.Left - b.Left;
        var dy = a.Top - b.Top;
        var dw = a.Width - b.Width;
        var dh = a.Height - b.Height;
        return Math.Sqrt(dx * dx + dy * dy) + Math.Abs(dw) + Math.Abs(dh);
    }

    private static DateTime RoundToMinute(DateTime t) =>
        new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);
}

/// <summary>
/// Pictures of windows, one PNG per record, taken while the window was still drawn so that
/// there is something to show once it is minimized. Everything here is best-effort: a
/// missing or unreadable picture just means the palette shows none.
/// </summary>
public static class PictureStore
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roost", "pictures");

    /// <summary>Wide enough to read a tab strip on when scaled into the preview panel; small
    /// enough that a hundred of them is a few tens of megabytes.</summary>
    public const int CaptureWidth = 960;

    /// <summary>Do not re-photograph a window more often than this. The hook fires on every
    /// Alt-Tab, and a fresh PrintWindow into a busy app on each one would be felt.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(20);

    /// <summary>Held while a record's picture timestamp is written and while the ledger is
    /// serialised, since captures run on worker threads and the ledger saves on the UI thread.</summary>
    public static readonly object Gate = new();

    private static string PathFor(WindowRecord r) => Path.Combine(Directory, r.Id.ToString("N") + ".png");

    /// <summary>
    /// Photographs a window into the record. Call off the UI thread: PrintWindow is a
    /// synchronous message into the target. Returns false when the window would not render
    /// (minimized, blank, gone).
    /// </summary>
    public static bool Capture(IntPtr hWnd, WindowRecord record)
    {
        try
        {
            if (WindowPreview.Capture(hWnd, CaptureWidth) is not BitmapSource image
                || WindowPreview.HasBlankBody(image))
                return false;

            System.IO.Directory.CreateDirectory(Directory);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));

            using (var file = File.Create(PathFor(record)))
                encoder.Save(file);

            lock (Gate)
                record.Pictured = DateTime.UtcNow;

            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"could not save a picture of \"{record.Title}\"", ex);
            return false;
        }
    }

    /// <summary>The stored picture, frozen for any thread, or null when there is none.</summary>
    public static BitmapSource? Load(WindowRecord record)
    {
        if (record.Pictured is null)
            return null;

        try
        {
            var path = PathFor(record);
            if (!File.Exists(path))
                return null;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();

            // A stored frame with nothing in its body was taken from an app that had stopped
            // painting. Better no picture than a white one; forget it so it gets retaken.
            if (WindowPreview.HasBlankBody(image))
            {
                record.Pictured = null;
                File.Delete(path);
                return null;
            }

            return image;
        }
        catch (Exception ex)
        {
            Log.Error($"could not read the picture of \"{record.Title}\"", ex);
            return null;
        }
    }

    /// <summary>Removes picture files whose records are gone.</summary>
    public static void DeleteExcept(IEnumerable<Guid> keep)
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
                return;

            var wanted = keep.Select(id => id.ToString("N") + ".png").ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.png"))
            {
                if (!wanted.Contains(Path.GetFileName(file)))
                    File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            Log.Error("could not tidy the pictures folder", ex);
        }
    }
}
