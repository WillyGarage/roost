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

    private sealed record Window(List<BrowserTabs.Tab> Tabs, int? X, int? Y, int? Width, int? Height);

    public static bool IsObsidian(string processName) => processName.Equals("Obsidian", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tabs of an Obsidian window, front one marked, or null when it cannot be worked out.</summary>
    public static IReadOnlyList<BrowserTabs.Tab>? Read(IntPtr hWnd)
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

            var layout = Path.Combine(vaultPath, ".obsidian", "workspace.json");
            if (!File.Exists(layout))
                return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(layout));
            var root = doc.RootElement;

            var windows = new List<Window>();

            if (root.TryGetProperty("main", out var main))
                windows.Add(new Window(Leaves(main), null, null, null, null));

            if (root.TryGetProperty("floating", out var floating) && floating.TryGetProperty("children", out var popouts))
            {
                foreach (var popout in popouts.EnumerateArray())
                    windows.Add(new Window(Leaves(popout), Int(popout, "x"), Int(popout, "y"), Int(popout, "width"), Int(popout, "height")));
            }

            // The window that has the front note as one of its tabs; nearest on screen if
            // several do (the same note can be open in two popouts).
            Native.GetWindowRect(hWnd, out var rect);

            var candidates = windows
                .Where(w => w.Tabs.Any(t => t.Title.Equals(note, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(w => w.X is null ? 1 : 0)
                .ThenBy(w => Distance(w, rect))
                .ToList();

            var chosen = candidates.FirstOrDefault();
            if (chosen is null)
                return null;

            return chosen.Tabs
                .Select(t => new BrowserTabs.Tab(t.Title, t.Title.Equals(note, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read Obsidian tabs for 0x{hWnd:X}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Every leaf under a layout node, in order: the tabs of a window.</summary>
    private static List<BrowserTabs.Tab> Leaves(JsonElement node)
    {
        var tabs = new List<BrowserTabs.Tab>();
        Walk(node, tabs);
        return tabs;
    }

    private static void Walk(JsonElement node, List<BrowserTabs.Tab> tabs)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return;

        if (node.TryGetProperty("type", out var type) && type.GetString() == "leaf")
        {
            var title = node.TryGetProperty("state", out var state) && state.TryGetProperty("title", out var t)
                ? t.GetString()
                : null;

            // A leaf without a title is an empty tab or a plugin view; still a tab.
            tabs.Add(new BrowserTabs.Tab(string.IsNullOrWhiteSpace(title) ? "New tab" : title!, false));
            return;
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            foreach (var child in children.EnumerateArray())
                Walk(child, tabs);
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
