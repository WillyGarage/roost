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
            var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
            var items = root.FindAll(TreeScope.Descendants, condition);

            if (items.Count == 0)
                return null;

            // A web page can contain its own tab controls (Chrome's own "What's New" page
            // does), and those come back as TabItems too. The browser's strip is the one
            // whose parent does not live inside the web content host. Group by parent and
            // take the strip; if several qualify, the longest is the strip.
            var strips = new Dictionary<AutomationElement, List<Tab>>();
            var walker = TreeWalker.ControlViewWalker;

            foreach (AutomationElement item in items)
            {
                var parent = walker.GetParent(item);
                if (parent is null || IsInsideWebContent(parent, walker))
                    continue;

                if (!strips.TryGetValue(parent, out var list))
                    strips[parent] = list = [];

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

                list.Add(new Tab(Clean(item.Current.Name), active));
            }

            return strips.Values.OrderByDescending(l => l.Count).FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not read tabs of 0x{hWnd:X}: {ex.Message}");
            return null;
        }
    }

    private static bool IsInsideWebContent(AutomationElement element, TreeWalker walker)
    {
        // Bounded walk: the tab strip sits a handful of levels below the window.
        for (var depth = 0; element is not null && depth < 12; depth++)
        {
            string? cls;
            try
            {
                cls = element.Current.ClassName;
            }
            catch
            {
                return false;
            }

            if (cls == "Chrome_RenderWidgetHostHWND")
                return true;

            element = walker.GetParent(element);
        }

        return false;
    }

    private static string Clean(string name) => HoverCardSuffix.Replace(name ?? "", "").Trim();
}
