using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

// WinForms is enabled in this project for the tray icon, and System.Drawing defines its
// own Brush, FontFamily and Clipboard. Alias the WPF ones.
using Clipboard = System.Windows.Clipboard;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;

namespace Roost.App;

/// <summary>
/// In-app documentation, opened from the tray menu.
///
/// Built in code rather than static XAML so that the hotkeys, file paths and status it
/// shows are the live ones, and so the config reference is generated from
/// <see cref="Config.Reference"/> instead of being a second copy that can drift.
/// </summary>
public partial class HelpWindow : Window
{
    private readonly Config _config;
    private readonly DesktopService _desktops;

    public HelpWindow(Config config, DesktopService desktops)
    {
        InitializeComponent();

        _config = config;
        _desktops = desktops;

        var version = typeof(HelpWindow).Assembly.GetName().Version;
        SubtitleText.Text =
            $"Move the active window to another virtual desktop.    " +
            $"v{version}    " +
            $"{(Log.IsElevated() ? "elevated" : "not elevated")}    " +
            $"{_desktops.List().Count} desktops";

        Build();
    }

    private void Build()
    {
        // ---- hotkeys -------------------------------------------------------
        Heading("Hotkeys");

        var anyHotkey = false;

        if (!string.IsNullOrWhiteSpace(_config.MoveWindowHotkey))
        {
            Row(_config.MoveWindowHotkey, "Open the palette with the active window, ready to move");
            anyHotkey = true;
        }

        if (!string.IsNullOrWhiteSpace(_config.SwitchDesktopHotkey))
        {
            Row(_config.SwitchDesktopHotkey, "Open the palette and switch desktop, moving nothing");
            anyHotkey = true;
        }

        if (!string.IsNullOrWhiteSpace(_config.SendToLastCreatedHotkey))
        {
            Row(_config.SendToLastCreatedHotkey, "Send the active window to the last desktop created");
            anyHotkey = true;
        }
        else
        {
            Row("(unbound)", "Send to last created desktop — set SendToLastCreatedHotkey to enable");
        }

        if (!anyHotkey)
            Note("No hotkeys are configured, so nothing will respond. Edit the config file.");

        Note("The default is Win plus the key above Tab (`): two keys, left hand, in the same " +
             "place on every keyboard layout. Letter chords follow the active layout instead " +
             "(on Dvorak, \"H\" is the physical QWERTY-J key). Windows keeps Win+A, Win+Q, " +
             "Win+S, Win+Z and Win+Tab for itself; run scripts\\probe-hotkeys.ps1 to find free " +
             "chords rather than guessing.");

        // ---- palette -------------------------------------------------------
        Heading("Inside the palette");

        Note("One hotkey, everything from there. The list shows every desktop and then every " +
             "open window, capped only by what fits on screen. The number on the right of a " +
             "desktop row is how many windows are on it; zero means it is a candidate for " +
             "deleting.");

        Note("Every key below is also printed along the bottom of the palette itself, so " +
             "there is nothing to look up while using it.");

        Row("type", "Search everything at once. Terms are separated by spaces and each can land " +
                    "on a desktop name, a window title, or an application name, in any order — " +
                    "\"obs ammi\" finds the Obsidian window called Ammi, \"comm slack\" the " +
                    "Slack window on the Comm desktop");
        Row("↑ ↓", "Move the selection. PageUp and PageDown jump further");
        Row("Enter", "Desktop row: go there, moving nothing. Window row: switch to its desktop " +
                     "and focus that exact window. A single click does the same");
        Row("Ctrl+Enter", "Move app there and stay. On a window row, \"there\" is that window's desktop");
        Row("Alt+Enter", "Move app there and follow it. Same on a window row");
        Row("Esc", "Back one step, or cancel from the list and hand focus back");

        Note("Type a name that matches no existing desktop and the last row offers to create " +
             "it. Enter creates it and switches to it, moving nothing; Ctrl+Enter creates it " +
             "and parks your window there; Alt+Enter creates it, moves your window, and " +
             "follows. With an empty search box the list starts with your most recent " +
             "destinations, then every open window.");

        Note("Window rows search top-level windows like the ones Windows exposes to Alt-Tab, " +
             "including minimized windows and windows on other desktops. For a browser window " +
             "that means its active tab title, not the inactive tabs hidden inside the " +
             "browser. A preview of the highlighted window appears beside the list when the " +
             "monitor has room for one.");

        Heading("Managing desktops");

        Note("These act on the highlighted desktop. The palette stays open afterwards so " +
             "several can be done in one visit.");

        Row("F2", "Rename. The search box becomes the edit field, pre-filled");
        Row("Ctrl+↑  Ctrl+↓", "Move the desktop one position earlier or later, updating live");
        Row("Delete", "Delete. Asks where its windows should go first");
        Row("F3", "Sort this desktop: walk every window on the desktop you are on and send each " +
                  "where it belongs (see below)");
        Row("F4", "Show it: bring the highlighted window up behind the palette without taking the " +
                  "typing focus, and take its picture. For a minimized window on another desktop " +
                  "this happens invisibly and just produces the picture");

        Note("Deleting never closes windows. It asks which desktop they should move to, " +
             "defaulting to the first one, and that list is filterable like any other. " +
             "Empty desktops still ask, since Windows needs somewhere to send anything that " +
             "appears in the meantime. Because that question is itself the confirmation, " +
             "there is no second one.");

        Note("Delete is also the search box's forward-delete key. It acts on the highlighted " +
             "desktop whenever the box has nothing selected and nothing to the right of the " +
             "caret, which is where the caret sits once you have typed a filter, and edits " +
             "the text otherwise.");

        // ---- sort mode -----------------------------------------------------
        Heading("Sort this desktop (F3)");

        Note("For a pile of windows on one desktop, most often the first desktop after a " +
             "restart. The list becomes a queue of the windows on the desktop you are standing " +
             "on, each with where Roost thinks it belongs and why: blue for a plain record " +
             "(\"last seen there\", \"was there before the restart\"), italic with a question " +
             "mark for a guess, grey \"stays here\" for a window that has only ever lived here. " +
             "Suggestions come from Roost's own record of where each window was; nothing is " +
             "ever moved without a keystroke from you.");

        Row("Enter", "Send the highlighted window to its suggestion, or ask where if it has none. " +
                     "The next window lights up. With windows marked, sends all of them");
        Row("Ctrl+Enter", "Pick another desktop for it (or for the marked ones). Typing a new name there creates it");
        Row("↓", "Leave it here and move on");
        Row("Ctrl+Space", "Mark or unmark the highlighted window. A bare Space does the same when the search box is empty");
        Row("Ctrl+A", "Mark everything shown, or unmark everything if it all is. Type a filter first to mark by app");
        Row("F4", "Show it behind the palette, and refresh its picture");
        Row("Delete", "Close the highlighted window, or the marked ones. The app gets the same request " +
                      "its own close button sends, so unsaved work still asks first");
        Row("Esc", "Back to the normal list");

        Note("Pictures. Windows has no picture of a minimized window and gives one to nobody, so " +
             "Roost takes its own: a window is photographed each time you leave it, and that " +
             "picture is what you see once it is minimized, captioned with how old it is. A " +
             "window Roost has never seen open says so, and F4 fetches one.");

        Note("Browser tabs. A Chrome or Edge window's picture only shows the tab in front, so " +
             "its other tabs are listed under the picture, the front one in bold, and the row " +
             "shows the tab count. Roost asks the browser for them through Windows' " +
             "accessibility interface, only for the windows it is showing.");

        Note("After a restart, a few minutes after you sign in, a tray notice says how many " +
             "windows on the current desktop probably belong elsewhere. Clicking it opens sort " +
             "mode. Chrome puts its own windows back where they were; everything else lands on " +
             "the first desktop, and that is the pile this is for.");

        // ---- config --------------------------------------------------------
        Heading("Config reference");
        Note($"File: {Config.FilePath}\nEdit it, save, then choose \"Reload config\" in the " +
             "tray menu. No restart needed. Delete the file to restore documented defaults.");

        foreach (var (key, defaultText, lines) in Config.Reference)
        {
            Setting(key, defaultText, string.Join(Environment.NewLine, lines));
        }

        // ---- locations -----------------------------------------------------
        Heading("Where things live");

        Row("Config", Config.FilePath);
        Row("Logs", Log.Directory);
        Row("State", System.IO.Path.Combine(Config.Directory, "state.json"));
        Row("Program", Environment.ProcessPath ?? "(unknown)");
        Row("Autostart", "Scheduled task \"Roost\", at logon, highest privileges");

        Note("State holds your recent destinations and a backup of every desktop name it has " +
             "seen. Logs are one file per day, pruned after 14 days, and every failed " +
             "operation records its error code there.");

        // ---- troubleshooting ----------------------------------------------
        Heading("If something stops working");

        if (!_desktops.CanMoveWindows)
            Note("MOVING WINDOWS IS CURRENTLY DISABLED. " + (_desktops.Unavailable ?? "") +
                 "\nThis usually means a Windows update changed the interfaces Roost relies on.");

        Setting("A hotkey does nothing",
            "",
            "Another application probably owns that chord. The log says so at startup.\n" +
            "Run scripts\\probe-hotkeys.ps1 to list what is free, then edit the config.");

        Setting("Windows will not move",
            "",
            "Windows exposes no supported API for this, so Roost uses internal interfaces\n" +
            "whose identifiers change between Windows builds. A major update can break\n" +
            "them. Roost checks at startup and disables moving rather than failing silently.\n" +
            "Diagnose with:  dotnet run --project spike\\Roost.Spike -- --internal");

        Setting("One window refuses to move",
            "",
            "Windows refuses to move a window that is pinned to all desktops, and shell\n" +
            "windows like the desktop and taskbar are ignored on purpose. If the window\n" +
            "belongs to a program running as administrator, Roost may need to be elevated\n" +
            "too; the autostart task already runs it elevated.");

        Setting("Desktop names disappeared",
            "",
            "An Explorer crash or a big Windows update can wipe the names Windows keeps.\n" +
            "Roost backs them up, so they can be put back:\n" +
            "  dotnet run --project spike\\Roost.Spike -- --restore-names          (preview)\n" +
            "  dotnet run --project spike\\Roost.Spike -- --restore-names --apply  (write)");

        Setting("Other useful commands",
            "",
            "  --current            which desktop am I on\n" +
            "  --switch <name>      switch desktops without the app\n" +
            "  --internal           full capability report for this Windows build\n" +
            "All via:  dotnet run --project spike\\Roost.Spike -- <command>");
    }

    // -----------------------------------------------------------------------
    // tiny layout helpers
    // -----------------------------------------------------------------------

    private void Heading(string text) => Body.Children.Add(new TextBlock
    {
        Text = text,
        FontSize = 16,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 20, 0, 8),
        Foreground = (Brush)FindResource("AccentBrush")
    });

    /// <summary>Two-column row: a short label and its explanation.</summary>
    private void Row(string label, string description)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new TextBlock
        {
            Text = label,
            FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap
        };

        var right = new TextBlock
        {
            Text = description,
            Foreground = (Brush)FindResource("DimBrush"),
            TextWrapping = TextWrapping.Wrap
        };

        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);

        Body.Children.Add(grid);
    }

    private void Note(string text) => Body.Children.Add(new TextBlock
    {
        Text = text,
        Margin = new Thickness(0, 8, 0, 4),
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)FindResource("DimBrush")
    });

    /// <summary>A named setting with its default and multi-line explanation.</summary>
    private void Setting(string key, string defaultText, string body)
    {
        var header = new TextBlock
        {
            Margin = new Thickness(0, 12, 0, 2),
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap
        };

        header.Inlines.Add(new Run(key)
        {
            FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
            FontWeight = FontWeights.SemiBold
        });

        if (!string.IsNullOrEmpty(defaultText))
            header.Inlines.Add(new Run($"    default: {defaultText}")
            {
                Foreground = (Brush)FindResource("DimBrush"),
                FontSize = 11
            });

        Body.Children.Add(header);

        Body.Children.Add(new TextBlock
        {
            Text = body,
            Margin = new Thickness(14, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("DimBrush")
        });
    }

    // -----------------------------------------------------------------------
    // buttons
    // -----------------------------------------------------------------------

    private void OnOpenConfig(object sender, RoutedEventArgs e) => OpenInShell(Config.FilePath);

    private void OnOpenLogs(object sender, RoutedEventArgs e) => OpenInShell(Log.Directory);

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Everything useful for a bug report in one paste: build, elevation, desktop count,
    /// interface status, configured hotkeys, and the tail of today's log.
    /// </summary>
    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"Roost {typeof(HelpWindow).Assembly.GetName().Version}");
        sb.AppendLine($"Windows {Environment.OSVersion.Version}");
        sb.AppendLine($"elevated: {Log.IsElevated()}");
        sb.AppendLine($"desktops: {_desktops.List().Count}");
        sb.AppendLine($"can move windows: {_desktops.CanMoveWindows}" +
                      (_desktops.CanMoveWindows ? "" : $" ({_desktops.Unavailable})"));
        sb.AppendLine($"move hotkey: {Or(_config.MoveWindowHotkey)}");
        sb.AppendLine($"switch hotkey: {Or(_config.SwitchDesktopHotkey)}");
        sb.AppendLine($"send-to-last hotkey: {Or(_config.SendToLastCreatedHotkey)}");
        sb.AppendLine();
        sb.AppendLine("--- last 40 log lines ---");

        try
        {
            var lines = System.IO.File.ReadAllLines(Log.CurrentFile);
            foreach (var line in lines.TakeLast(40))
                sb.AppendLine(line);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(could not read the log: {ex.Message})");
        }

        try
        {
            Clipboard.SetText(sb.ToString());

            // Confirm on the button itself. Appending to the document would leave a
            // growing pile of notices at the bottom, one per click.
            if (sender is System.Windows.Controls.Button button)
            {
                var original = button.Content;
                button.Content = "Copied";

                var revert = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(2)
                };

                revert.Tick += (_, _) =>
                {
                    button.Content = original;
                    revert.Stop();
                };

                revert.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error("could not copy diagnostics", ex);
        }

        static string Or(string s) => string.IsNullOrWhiteSpace(s) ? "(unbound)" : s;
    }

    private static void OpenInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"could not open {path}", ex);
        }
    }
}
