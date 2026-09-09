using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Roost.App;

/// <summary>
/// The tabs inside a Chrome or Edge window, read through UI Automation.
///
/// A browser window's title, and its picture, only ever show the tab in front. The other
/// tabs are what actually tell six windows all called "BlueSphereAI" apart, and Windows
/// has no idea they exist. Chromium does expose its tab strip to accessibility clients,
/// though, as TabItem elements, and asking for them works for a window on another desktop
/// and for a minimized one (verified 2026-09-09: 385 ms for the first window asked about,
/// 30-40 ms for each after that).
///
/// The cost worth knowing: the first accessibility query switches Chromium into its
/// accessibility mode, which it keeps for as long as something keeps asking and drops
/// about 30 seconds after the asking stops. So this is only ever called on demand, for
/// windows the palette is about to show something for, never on a timer.
/// </summary>
public static class BrowserTabs
{
    public sealed record Tab(string Title, bool Active);

    /// <summary>
    /// Process names whose windows have a Chromium tab strip. Electron apps share the
    /// window class but not the tab strip, so this goes by process rather than class.
    /// </summary>
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "opera", "chromium"
    };

    /// <summary>
    /// Chrome appends its hover-card text to the accessible name of a tab: "Inbox - Memory
    /// usage - 30.0 MB", sometimes "- Audio playing" or "- Muted" too. None of that is the
    /// title.
    /// </summary>
    private static readonly Regex HoverCardSuffix = new(
        @"\s+-\s+(Memory usage\s+-\s+.*|Audio playing|Muted|Playing media|Camera or microphone recording|Camera and microphone recording|Screen sharing)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsBrowser(string processName) => Browsers.Contains(processName);

    /// <summary>
    /// The tabs of a browser window, in strip order, or null when the window is not a
    /// browser or would not answer. Call off the UI thread: the first query can take most
    /// of a second while the browser wakes its accessibility tree.
    /// </summary>
    public static IReadOnlyList<Tab>? Read(IntPtr hWnd, string processName)
    {
        if (!IsBrowser(processName))
            return null;

        try
        {
            var root = AutomationElement.FromHandle(hWnd);

            // Chromium's strip does not always answer the first time: the accessibility tree
            // is built lazily and a window nobody has asked about before can hand back only
            // the page's own tab controls. One more ask after a beat is enough in practice.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var tabs = ReadOnce(root);
                if (tabs is { Count: > 0 })
                    return tabs;

                Thread.Sleep(300);
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read tabs of 0x{hWnd:X}: {ex.Message}");
            return null;
        }
    }

    private static readonly PropertyCondition TabItems =
        new(AutomationElement.ControlTypeProperty, ControlType.TabItem);

    private static List<Tab>? ReadOnce(AutomationElement root)
    {
        // The direct route: Chromium's tab strip is a views control whose accessibility class
        // name is its C++ class, TabContainerImpl (verified 2026-09-09 on Chrome 140-era). Its
        // children are the tabs, in order, and nothing on a web page can be inside it.
        var strip = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ClassNameProperty, "TabContainerImpl"));

        if (strip is not null)
        {
            var direct = Collect(strip.FindAll(TreeScope.Children, TabItems));
            if (direct.Count > 0)
                return direct;
        }

        // Fallback for a Chromium that has renamed the class: every TabItem in the window,
        // grouped by parent. A web page can contain its own tab controls (a site's "Meta Ads
        // | Google Ads" switcher, Chrome's own "What's New" page), and everything on a page
        // sits under a Document element, which the browser's strip never does. Drop groups
        // under a Document; of the rest, the one nearest the window root is the strip.
        var items = root.FindAll(TreeScope.Descendants, TabItems);
        var walker = TreeWalker.ControlViewWalker;
        var strips = new Dictionary<AutomationElement, (int Depth, List<Tab> Tabs)>();

        foreach (AutomationElement item in items)
        {
            var parent = walker.GetParent(item);
            if (parent is null)
                continue;

            if (!strips.TryGetValue(parent, out var group))
            {
                var depth = DepthOutsideDocument(parent, root, walker);
                if (depth < 0)
                    continue; // inside the page

                strips[parent] = group = (depth, []);
            }

            group.Tabs.Add(Describe(item));
        }

        return strips.Values
            .OrderBy(s => s.Depth)
            .ThenByDescending(s => s.Tabs.Count)
            .Select(s => s.Tabs)
            .FirstOrDefault();
    }

    private static List<Tab> Collect(AutomationElementCollection items)
    {
        var tabs = new List<Tab>(items.Count);
        foreach (AutomationElement item in items)
            tabs.Add(Describe(item));
        return tabs;
    }

    private static Tab Describe(AutomationElement item)
    {
        var active = false;
        try
        {
            if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern))
                active = ((SelectionItemPattern)pattern).Current.IsSelected;
        }
        catch
        {
            // Not every tab answers; an unknown selection state is just "not front".
        }

        return new Tab(Clean(item.Current.Name), active);
    }

    /// <summary>
    /// How many levels below the window an element sits, or -1 if any ancestor is a
    /// Document (web content) or the legacy render-widget host class. Bounded: the strip
    /// is a handful of levels down; a page's controls can be dozens.
    /// </summary>
    private static int DepthOutsideDocument(AutomationElement element, AutomationElement root, TreeWalker walker)
    {
        var depth = 0;

        for (var e = element; e is not null && depth < 24; e = walker.GetParent(e), depth++)
        {
            try
            {
                if (Automation.Compare(e, root))
                    return depth;

                var type = e.Current.ControlType;
                if (type == ControlType.Document || e.Current.ClassName == "Chrome_RenderWidgetHostHWND")
                    return -1;
            }
            catch
            {
                return -1;
            }
        }

        return depth;
    }

    private static string Clean(string name) => HoverCardSuffix.Replace(name ?? "", "").Trim();
}
