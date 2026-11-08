using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Roost.Interop;

namespace Roost.App;

/// <summary>
/// The tabs inside an Obsidian window, read from the vault's own layout file.
///
/// Obsidian is Electron, and Electron exposes nothing to UI Automation unless a screen
/// reader is running: asking an Obsidian window for TabItems returns zero (checked
/// 2026-09-09). But Obsidian writes its whole layout to
/// <c>&lt;vault&gt;/.obsidian/workspace.json</c> on every change: the main window and each
/// popout window, with the popout's screen rectangle, and every tab's file and title. The
/// window title is "&lt;note&gt; - &lt;vault&gt; - Obsidian &lt;version&gt;", which names the
/// vault (so the file can be found) and the front tab (so the right window can be picked
/// when two show the same note). Position settles ties.
/// </summary>
public static class ObsidianTabs
{
    private static readonly Regex Title = new(@"^(?<note>.*?) - (?<vault>[^-]+?) - Obsidian(?: .*)?$", RegexOptions.Compiled);

    private static string VaultsFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obsidian", "obsidian.json");

    private sealed record Window(List<Leaf> Tabs, int Groups, int? X, int? Y, int? Width, int? Height);

    /// <summary>One tab as the layout file records it: which tab group of its window it sits
    /// in, and where in that group's strip.</summary>
    private sealed record Leaf(string Id, string Title, string? File, int Group, int Position, int GroupSize);

    /// <summary>
    /// A tab of an Obsidian window, with what it takes to bring it to the front.
    /// <see cref="Position"/> counts from 0 within the tab's own group; <see cref="Switchable"/>
    /// is false when the window is split into several groups, because Obsidian's go-to-tab
    /// keys act on whichever group has focus, and nothing outside Obsidian says which that is.
    /// <see cref="Layout"/> and <see cref="Siblings"/> say where to look, and which leaf ids
    /// belong to this tab's window, so <see cref="SwitchTo"/> can tell when Obsidian has
    /// caught up with which window is in use.
    /// </summary>
    public sealed record NoteTab(string Title, bool Front, int Position, int GroupSize, bool Switchable,
        string Layout, IReadOnlySet<string> Siblings, string? NotePath);

    /// <summary>The parsed layout, kept until Obsidian rewrites the file. Read from the UI
    /// thread on every keystroke of a search and from the preview workers, hence the lock.</summary>
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (DateTime Written, List<Window> Windows)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsObsidian(string processName) => processName.Equals("Obsidian", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tabs of an Obsidian window, front one marked, or null when it cannot be worked out.</summary>
    public static IReadOnlyList<BrowserTabs.Tab>? Read(IntPtr hWnd) =>
        ReadNotes(hWnd)?.Select(t => new BrowserTabs.Tab(t.Title, t.Front)).ToList();

    /// <summary>The same tabs with their positions, for searching them and switching to one.</summary>
    public static IReadOnlyList<NoteTab>? ReadNotes(IntPtr hWnd)
    {
        try
        {
            var match = Title.Match(Native.GetWindowTitle(hWnd));
            if (!match.Success)
                return null;

            var note = match.Groups["note"].Value.Trim();
            var vault = match.Groups["vault"].Value.Trim();

            var vaultPath = FindVault(vault);
            if (vaultPath is null)
                return null;

            var file = Path.Combine(vaultPath, ".obsidian", "workspace.json");
            var windows = Layout(file);
            if (windows is null)
                return null;

            // The window that has the front note as one of its tabs; nearest on screen if
            // several do (the same note can be open in two popouts).
            Native.GetWindowRect(hWnd, out var rect);

            var chosen = windows
                .Where(w => w.Tabs.Any(t => t.Title.Equals(note, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(w => w.X is null ? 1 : 0)
                .ThenBy(w => Distance(w, rect))
                .FirstOrDefault();

            if (chosen is null)
                return null;

            var switchable = chosen.Groups == 1 && !TabKeysRebound(vaultPath);
            var siblings = chosen.Tabs.Select(t => t.Id).ToHashSet();

            return chosen.Tabs
                .Select(t => new NoteTab(t.Title, t.Title.Equals(note, StringComparison.OrdinalIgnoreCase),
                    t.Position, t.GroupSize, switchable, file, siblings,
                    t.File is null ? null : Path.Combine(vaultPath, t.File.Replace('/', Path.DirectorySeparatorChar))))
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read Obsidian tabs for 0x{hWnd:X}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Brings a background tab of an Obsidian window to the front, once that window has
    /// focus. Call off the UI thread, after the window has been asked to come forward.
    ///
    /// Obsidian has no outside way to pick a tab in a given window: its open-note link opens
    /// the note in the active window, not the one that already holds it, and with a dozen
    /// popouts that is the wrong one more often than not. What it does have is go-to-tab keys,
    /// on by default and acting on the tab strip of Obsidian's active tab: Ctrl+1 to Ctrl+8
    /// for the first eight tabs, Ctrl+9 for the last, Ctrl+Tab and Ctrl+Shift+Tab to step. So
    /// a tab past the eighth is reached from whichever of the eighth or the last is nearer.
    /// </summary>
    public static bool SwitchTo(IntPtr hWnd, NoteTab tab)
    {
        if (tab.Front || !tab.Switchable)
            return false;

        // Focus lands asynchronously, more so after a desktop switch. Keys sent before it
        // arrives go to whatever had it before, so wait for the window to actually be in
        // front.
        var deadline = Environment.TickCount64 + 2000;
        while (Native.GetForegroundWindow() != hWnd)
        {
            if (Environment.TickCount64 > deadline)
            {
                Log.Warn($"Obsidian window 0x{hWnd:X} never came to the front; left on its front tab");
                return false;
            }

            Thread.Sleep(50);
        }

        // In front is not enough. The go-to-tab keys act on Obsidian's active tab, which is
        // vault-wide, and Obsidian moves it to a window that gains focus only some time after
        // Windows does. Keys sent 120 ms after focus switched the previously used popout's tabs
        // instead, and Obsidian raised that window over this one (2026-11-08). So wait until
        // the layout file records the active tab inside this window: Obsidian wrote it about a
        // second after a plain focus change, measured the same day.
        deadline = Environment.TickCount64 + 3000;
        while (!ActiveIsAmong(tab.Layout, tab.Siblings))
        {
            if (Environment.TickCount64 > deadline || Native.GetForegroundWindow() != hWnd)
            {
                Log.Warn($"Obsidian did not take 0x{hWnd:X} as its active window in time; left on its front tab");
                return false;
            }

            Thread.Sleep(50);
        }

        var last = tab.GroupSize - 1;

        if (tab.Position < 8)
            Native.SendChord(Digit(tab.Position + 1), Native.VK_CONTROL);
        else if (tab.Position == last)
            Native.SendChord(Digit(9), Native.VK_CONTROL);
        else if (tab.Position - 7 <= last - tab.Position)
        {
            Native.SendChord(Digit(8), Native.VK_CONTROL);
            for (var i = 7; i < tab.Position; i++)
                Native.SendChord(Native.VK_TAB, Native.VK_CONTROL);
        }
        else
        {
            Native.SendChord(Digit(9), Native.VK_CONTROL);
            for (var i = last; i > tab.Position; i--)
                Native.SendChord(Native.VK_TAB, Native.VK_CONTROL, Native.VK_SHIFT);
        }

        Log.Info($"switched Obsidian 0x{hWnd:X} to tab {tab.Position + 1} of {tab.GroupSize}");
        return true;
    }

    /// <summary>Whether the layout file's active tab is one of these leaves.</summary>
    private static bool ActiveIsAmong(string layout, IReadOnlySet<string> leaves)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(layout));
            return doc.RootElement.TryGetProperty("active", out var active)
                && active.GetString() is { } id && leaves.Contains(id);
        }
        catch (IOException)
        {
            // Obsidian mid-write. The next look will do.
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

        private static ushort Digit(int n) => (ushort)(0x30 + n);

    /// <summary>
    /// True when the vault has changed any of the go-to-tab or next/previous-tab keys. The
    /// keystrokes above would then do something else, or nothing, so the window is only
    /// focused. Any mention counts, including an empty binding that just removes the key.
    /// </summary>
    private static bool TabKeysRebound(string vaultPath)
    {
        try
        {
            var file = Path.Combine(vaultPath, ".obsidian", "hotkeys.json");
            if (!File.Exists(file))
                return false;

            using var doc = JsonDocument.Parse(File.ReadAllText(file));

            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Any(p =>
                p.Name.StartsWith("workspace:goto-tab-", StringComparison.Ordinal)
                || p.Name is "workspace:goto-last-tab" or "workspace:next-tab" or "workspace:previous-tab");
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read Obsidian hotkeys: {ex.Message}");
            return true;
        }
    }

    /// <summary>One line of a note as the preview draws it.</summary>
    public sealed record NoteLine(string Text, bool Heading);

    private static readonly Regex Emphasis = new(@"(\*\*|__|==|~~|`)", RegexOptions.Compiled);
    private static readonly Regex WikiLink = new(@"\[\[(?:[^\]|]*\|)?([^\]]*)\]\]", RegexOptions.Compiled);

    /// <summary>
    /// The start of a note's text, lightly tidied, for the preview of a back tab. The window's
    /// picture shows whatever tab is in front, and a back tab cannot be photographed without
    /// switching to it on screen, so the note's own file stands in. Markdown is reduced to what
    /// reads cleanly as plain text: headings bold, bullets and checkboxes as symbols, emphasis
    /// markers and link brackets dropped, front matter skipped. Null when the file cannot be read.
    /// </summary>
    public static IReadOnlyList<NoteLine>? ReadNoteStart(string path, int maxLines)
    {
        try
        {
            var lines = new List<NoteLine>();
            using var reader = new StreamReader(path);

            var first = true;
            var inFrontMatter = false;

            while (lines.Count < maxLines && reader.ReadLine() is { } raw)
            {
                if (first && raw.Trim() == "---") { inFrontMatter = true; first = false; continue; }
                first = false;

                if (inFrontMatter)
                {
                    if (raw.Trim() == "---")
                        inFrontMatter = false;
                    continue;
                }

                var indent = raw.Length - raw.TrimStart().Length;
                var line = raw.Trim();
                var heading = false;

                if (line.StartsWith('#'))
                {
                    line = line.TrimStart('#').Trim();
                    heading = true;
                }
                else if (line.StartsWith("- [ ] ") || line.StartsWith("* [ ] "))
                    line = "☐ " + line[6..];
                else if (line.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("* [x] ", StringComparison.OrdinalIgnoreCase))
                    line = "☑ " + line[6..];
                else if (line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("+ "))
                {
                    var rest = line[2..].Trim();

                    // "- # Heading": Obsidian draws a heading on a bullet line.
                    if (rest.StartsWith('#'))
                    {
                        rest = rest.TrimStart('#').Trim();
                        heading = true;
                    }

                    line = "• " + rest;
                }
                else if (line is "-" or "*" or "+")
                    line = ""; // an empty bullet

                line = WikiLink.Replace(line, "$1");
                line = Emphasis.Replace(line, "");

                // Blank lines kept, but never two in a row: they space paragraphs, nothing more.
                if (line.Length == 0 && (lines.Count == 0 || lines[^1].Text.Length == 0))
                    continue;

                lines.Add(new NoteLine(new string(' ', Math.Min(indent, 8) * 2) + line, heading));
            }

            return lines;
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read note for preview: {ex.Message}");
            return null;
        }
    }

    /// <summary>Every window in a vault's layout file: the main one, then each popout.</summary>
    private static List<Window>? Layout(string file)
    {
        if (!File.Exists(file))
            return null;

        var written = File.GetLastWriteTimeUtc(file);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(file, out var cached) && cached.Written == written)
                return cached.Windows;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var root = doc.RootElement;

        var windows = new List<Window>();

        if (root.TryGetProperty("main", out var main))
            windows.Add(Describe(main, null, null, null, null));

        if (root.TryGetProperty("floating", out var floating) && floating.TryGetProperty("children", out var popouts))
        {
            foreach (var popout in popouts.EnumerateArray())
                windows.Add(Describe(popout, Int(popout, "x"), Int(popout, "y"), Int(popout, "width"), Int(popout, "height")));
        }

        lock (CacheLock)
            Cache[file] = (written, windows);

        return windows;
    }

    private static Window Describe(JsonElement node, int? x, int? y, int? width, int? height)
    {
        var tabs = new List<Leaf>();
        var groups = 0;
        Walk(node, tabs, ref groups);
        return new Window(tabs, groups, x, y, width, height);
    }

    /// <summary>
    /// Every leaf under a layout node, in order: the tabs of a window. Leaves live in "tabs"
    /// nodes, one per tab group; a window split side by side has several.
    /// </summary>
    private static void Walk(JsonElement node, List<Leaf> tabs, ref int groups)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("children", out var children)
            || children.ValueKind != JsonValueKind.Array)
            return;

        var isGroup = node.TryGetProperty("type", out var type) && type.GetString() == "tabs";
        var leaves = children.EnumerateArray()
            .Where(c => c.TryGetProperty("type", out var t) && t.GetString() == "leaf")
            .ToList();

        if (isGroup || leaves.Count > 0)
        {
            var group = groups++;

            for (var i = 0; i < leaves.Count; i++)
            {
                var title = leaves[i].TryGetProperty("state", out var state) && state.TryGetProperty("title", out var t)
                    ? t.GetString()
                    : null;

                // A leaf without a title is an empty tab or a plugin view; still a tab.
                var id = leaves[i].TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";

                // The note itself, vault-relative, for a markdown tab; absent on an empty tab
                // or a plugin view, which have nothing to preview.
                var noteFile = state.ValueKind == JsonValueKind.Object
                    && state.TryGetProperty("state", out var inner) && inner.ValueKind == JsonValueKind.Object
                    && inner.TryGetProperty("file", out var f) && f.GetString() is { } path
                    && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                        ? path
                        : null;

                tabs.Add(new Leaf(id, string.IsNullOrWhiteSpace(title) ? "New tab" : title!, noteFile, group, i, leaves.Count));
            }
        }

        foreach (var child in children.EnumerateArray())
            if (!(child.TryGetProperty("type", out var t) && t.GetString() == "leaf"))
                Walk(child, tabs, ref groups);
    }

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static double Distance(Window w, Native.RECT rect)
    {
        if (w.X is null || w.Y is null)
            return double.MaxValue / 2;

        var dx = w.X.Value - rect.Left;
        var dy = w.Y.Value - rect.Top;
        return Math.Sqrt(dx * dx + dy * dy) + Math.Abs((w.Width ?? rect.Width) - rect.Width);
    }

    /// <summary>The folder of the vault with this name, from Obsidian's own list of vaults.</summary>
    private static string? FindVault(string name)
    {
        if (!File.Exists(VaultsFile))
            return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(VaultsFile));

        if (!doc.RootElement.TryGetProperty("vaults", out var vaults))
            return null;

        foreach (var vault in vaults.EnumerateObject())
        {
            if (vault.Value.TryGetProperty("path", out var p) && p.GetString() is { } path
                && Path.GetFileName(path.TrimEnd('\\', '/')).Equals(name, StringComparison.OrdinalIgnoreCase))
                return path;
        }

        return null;
    }
}

/// <summary>
/// One place to ask "what tabs does this window have", whatever the app: browsers through
/// UI Automation, Obsidian through its layout file.
/// </summary>
public static class WindowTabs
{
    public static bool Supports(string processName) =>
        BrowserTabs.IsBrowser(processName) || ObsidianTabs.IsObsidian(processName);

    /// <summary>True when reading may need the window restored first (browsers only).</summary>
    public static bool NeedsWindowShowing(string processName) => BrowserTabs.IsBrowser(processName);

    public static IReadOnlyList<BrowserTabs.Tab>? Read(IntPtr hWnd, string processName) =>
        ObsidianTabs.IsObsidian(processName) ? ObsidianTabs.Read(hWnd) : BrowserTabs.Read(hWnd, processName);
}
