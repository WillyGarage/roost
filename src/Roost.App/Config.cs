using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Roost.App;

/// <summary>
/// User settings, stored as JSON next to the state file so both are easy to inspect
/// and hand-edit. Written back on first run so the file always documents itself.
/// </summary>
public sealed class Config
{
    // ---- hotkeys -----------------------------------------------------------
    // Format: modifiers joined by '+' then a key, e.g. "Win+Ctrl+K" or "Win+Backtick".
    // Recognised modifiers: Win, Ctrl, Alt, Shift. Empty string disables the hotkey.
    //
    // The default is Win+` (the key above Tab): two keys, both under the left hand
    // without moving it. Chosen 2026-09-09 after probing the far-left alternatives on this
    // machine. Win+A, Win+Q, Win+S, Win+Z, Win+Tab and Win+1 are all held by Windows
    // itself and RegisterHotKey refuses them; Win+` and Win+Esc were free. A two-modifier
    // chord with no key (Shift+Win alone) would need a low-level keyboard hook, which this
    // app deliberately does not install. The earlier default was Win+Ctrl+H, picked for a
    // Dvorak right hand; it still works if set here.
    //
    // Virtual-key codes follow the active keyboard layout for letters, so a letter chord
    // moves with the layout. The backtick key is in the same place on Dvorak and QWERTY.
    // Run scripts\probe-hotkeys.ps1 to check a machine rather than guessing.

    /// <summary>Opens the palette with the active window ready to move. Win + the key above Tab.</summary>
    public string MoveWindowHotkey { get; set; } = "Win+Backtick";

    /// <summary>Opens the palette to switch desktops. Unbound by default: the move hotkey is the single entry point.</summary>
    public string SwitchDesktopHotkey { get; set; } = "";

    /// <summary>
    /// Sends the active window straight to the most recently created desktop with no
    /// palette.
    ///
    /// Unbound by default: it turned out not to be needed in practice, since typing two
    /// or three characters into the palette is already fast enough. The implementation is
    /// kept because it costs nothing to keep and the wiring is done; set a chord here to
    /// turn it back on. Available right-hand Dvorak options include Win+Ctrl+G and
    /// Win+Ctrl+R.
    /// </summary>
    public string SendToLastCreatedHotkey { get; set; } = "";

    // ---- behaviour ---------------------------------------------------------

    /// <summary>
    /// Switch to the destination after moving a window via SendToLastCreatedHotkey (the
    /// no-palette action). Inside the palette this has no effect: Ctrl+Enter always stays
    /// and Alt+Enter always follows.
    /// </summary>
    public bool FollowWindowAfterMove { get; set; } = true;

    /// <summary>
    /// Place a newly created desktop directly after the current one instead of at the
    /// far right. Verified working on 26200; harmless if the call fails.
    /// </summary>
    public bool InsertNewDesktopAfterCurrent { get; set; } = true;

    /// <summary>How many recently used destinations to float to the top of the list.</summary>
    public int RecentDestinationCount { get; set; } = 5;

    /// <summary>
    /// Show a picture of the highlighted window when a window row is selected. Captured on a
    /// background thread and cached, so it costs nothing until a window row is visited.
    /// </summary>
    public bool ShowWindowPreview { get; set; } = true;

    /// <summary>Show a tray balloon when an operation fails. Errors always reach the log.</summary>
    public bool ShowErrorNotifications { get; set; } = true;

    // ---- remembering windows -------------------------------------------------

    /// <summary>
    /// Keep a record of every open window (app, title, size, desktop) and take a picture of a
    /// window each time you leave it. The record is what lets "Sort this desktop" suggest
    /// where a window belongs, and the pictures are what the palette shows for a minimized
    /// window, which Windows otherwise has no picture of. Stored under %APPDATA%\Roost and
    /// %LOCALAPPDATA%\Roost\pictures. Off means no suggestions and no pictures of minimized
    /// windows; nothing else changes.
    /// </summary>
    public bool RememberWindows { get; set; } = true;

    /// <summary>
    /// After a restart, once the apps have had a few minutes to reopen, show a tray notice
    /// saying how many windows on the current desktop probably belong elsewhere, with a
    /// click to open "Sort this desktop". Nothing is ever moved automatically.
    /// </summary>
    public bool RestartNotice { get; set; } = true;

    /// <summary>
    /// For a Chrome or Edge window, list its tabs under the picture and show the tab count on
    /// its row. Read through Windows UI Automation, which switches the browser into its
    /// accessibility mode while it is being asked; the browser drops back out about 30
    /// seconds after the palette closes. Turn this off if the browser ever feels slower
    /// while Roost is open.
    /// </summary>
    public bool ShowBrowserTabs { get; set; } = true;

    /// <summary>
    /// In "Sort this desktop", replace the single preview with a grid of every window on the
    /// desktop as pictures, sized so the whole pile fits. Tried and set aside on 2026-09-09
    /// in favour of the list-plus-preview view that the rest of the palette uses: the
    /// desktop row's mosaic already answers "what is on here", and sorting is done one
    /// window at a time. Kept because it may yet earn its place.
    /// </summary>
    public bool SortShowGrid { get; set; } = false;

    // ---- persistence -------------------------------------------------------

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roost");

    public static string FilePath { get; } = Path.Combine(Directory, "config.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,

        // The file we write is documented with // comments, which strict JSON forbids.
        // Skip them on read so our own output round-trips, and so a hand-edited file
        // keeps its notes instead of being rejected as corrupt.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Used when writing values into the documented file. The default encoder escapes '+'
    /// as +, which is valid JSON but turns "Win+Ctrl+H" into line noise in a file
    /// people are meant to hand-edit. Relaxed escaping is safe here: this goes to a local
    /// file, never into HTML or a web response.
    /// </summary>
    private static readonly JsonSerializerOptions ValueOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Per-setting documentation, used both to comment the config file and to build the
    /// reference in the Help window. Kept in one place so the two cannot disagree.
    /// </summary>
    public static readonly (string Key, string Default, string[] Lines)[] Reference =
    [
        ("MoveWindowHotkey", "Win+Backtick",
        [
            "The main hotkey. Opens the palette with the active window captured, so",
            "Ctrl+Enter and Alt+Enter can move it. Everything else is reachable from",
            "there too: go to a desktop, create, rename, reorder, delete, sort. Every",
            "key is listed along the bottom of the palette.",
            "Default Win+Backtick is Win plus the key above Tab: two keys, left hand.",
            "Format: modifiers joined by '+' then a key, e.g. \"Win+Ctrl+H\".",
            "Modifiers: Win, Ctrl, Alt, Shift. At least one is required.",
            "Keys: any letter or digit, F1-F24, Space, Enter, Tab, Backtick, arrows,",
            "Insert, Delete, Home, End, PageUp, PageDown.",
            "Set to \"\" to disable.",
            "NOTE: letter codes follow the active keyboard layout. On Dvorak, \"H\" is",
            "the physical QWERTY-J key. Windows holds Win+A, Win+Q, Win+S, Win+Z and",
            "Win+Tab for itself; run scripts\\probe-hotkeys.ps1 to see what is free."
        ]),

        ("SwitchDesktopHotkey", "\"\" (disabled)",
        [
            "Opens the SAME palette, but without the move-related keys, since there is",
            "never a captured window to move. Enter already goes to the desktop from",
            "the main hotkey too, so this is a leaner view, not a different action.",
            "Unbound by default: the move hotkey is the single entry point. Set a chord",
            "here if you want a second, leaner-looking way in."
        ]),

        ("SendToLastCreatedHotkey", "\"\" (disabled)",
        [
            "Sends the active window straight to the most recently created desktop,",
            "with no palette. Intended for 'I just made a project desktop, now send",
            "several more windows there'.",
            "Unbound by default because typing two or three characters in the palette",
            "turned out to be fast enough. Set a chord to enable it."
        ]),

        ("FollowWindowAfterMove", "true",
        [
            "Only affects SendToLastCreatedHotkey, which has no palette to give it a",
            "modifier key.",
            "true  = after moving a window, switch to its destination.",
            "false = move it and stay where you are.",
            "Inside the palette this is fixed: Ctrl+Enter always stays and Alt+Enter",
            "always follows, regardless of this setting."
        ]),

        ("InsertNewDesktopAfterCurrent", "true",
        [
            "true  = a newly created desktop is placed immediately after the one you",
            "        are on, so related projects stay next to each other.",
            "false = leave it at the far right, which is where Windows puts it.",
            "Desktops are tracked by ID, not position, so reordering breaks nothing."
        ]),

        ("RecentDestinationCount", "5",
        [
            "How many recently used destinations float to the top of the palette when",
            "the search box is empty. 0 disables the recents section."
        ]),

        ("ShowWindowPreview", "true",
        [
            "When a window row is highlighted, show a picture of that window so",
            "three identically titled browser windows can be told apart.",
            "Captured on a background thread and cached, so it never delays typing.",
            "Some apps decline to be captured and a minimised window has nothing to",
            "show; those read \"No preview available\".",
            "false = leave the search as a plain list."
        ]),

        ("ShowErrorNotifications", "true",
        [
            "Show a tray balloon when an operation fails.",
            "Failures are always written to the log regardless of this setting."
        ]),

        ("RememberWindows", "true",
        [
            "Keep a record of every open window (app, title, size, desktop) and take a",
            "picture of a window each time you leave it. The record is where \"Sort this",
            "desktop\" (F3) gets its suggestions, and the pictures are what the palette",
            "shows for a minimized window, which Windows has no picture of.",
            "Stored in windows.json next to this file and in",
            "%LOCALAPPDATA%\\Roost\\pictures. Nothing is ever moved automatically.",
            "false = no suggestions, no pictures of minimized windows."
        ]),

        ("RestartNotice", "true",
        [
            "After a restart, once apps have had a few minutes to reopen, show a tray",
            "notice with how many windows on the current desktop probably belong",
            "elsewhere. Clicking it opens Sort this desktop. Needs RememberWindows."
        ]),

        ("ShowBrowserTabs", "true",
        [
            "For a Chrome or Edge window, list its tabs under the picture and put the",
            "tab count on its row. Read through Windows UI Automation, which switches",
            "the browser into its accessibility mode while it is being asked; it drops",
            "back out about 30 seconds after the asking stops.",
            "false = titles and pictures only. Try this first if the browser ever feels",
            "slower while Roost is open."
        ]),

        ("SortShowGrid", "false",
        [
            "Experimental. In Sort this desktop (F3), show every window on the desktop",
            "as a grid of pictures across the screen instead of the single preview.",
            "Off by default: the list-plus-preview view won out in use."
        ])
    ];

    /// <summary>
    /// Emits the config as JSON with the reference comments inline, so the file explains
    /// itself to whoever opens it. Values come from this instance.
    /// </summary>
    public string ToCommentedJson()
    {
        var values = new Dictionary<string, object>
        {
            [nameof(MoveWindowHotkey)] = MoveWindowHotkey,
            [nameof(SwitchDesktopHotkey)] = SwitchDesktopHotkey,
            [nameof(SendToLastCreatedHotkey)] = SendToLastCreatedHotkey,
            [nameof(FollowWindowAfterMove)] = FollowWindowAfterMove,
            [nameof(InsertNewDesktopAfterCurrent)] = InsertNewDesktopAfterCurrent,
            [nameof(RecentDestinationCount)] = RecentDestinationCount,
            [nameof(ShowWindowPreview)] = ShowWindowPreview,
            [nameof(ShowErrorNotifications)] = ShowErrorNotifications,
            [nameof(RememberWindows)] = RememberWindows,
            [nameof(RestartNotice)] = RestartNotice,
            [nameof(ShowBrowserTabs)] = ShowBrowserTabs,
            [nameof(SortShowGrid)] = SortShowGrid
        };

        var sb = new StringBuilder();

        sb.AppendLine("// Roost configuration");
        sb.AppendLine("//");
        sb.AppendLine("// Edit, save, then use \"Reload config\" in the tray menu. No restart needed.");
        sb.AppendLine("// Delete this file to get the documented defaults back.");
        sb.AppendLine("// Comments are preserved by Roost but will be lost if another tool rewrites it.");
        sb.AppendLine("//");
        sb.AppendLine("// The tray menu's \"Help\" entry shows this same reference plus the hotkeys,");
        sb.AppendLine("// palette keys, file locations, and troubleshooting steps.");
        sb.AppendLine("{");

        var index = 0;

        foreach (var (key, defaultText, lines) in Reference)
        {
            if (index > 0)
                sb.AppendLine();

            foreach (var line in lines)
                sb.AppendLine($"  // {line}");

            sb.AppendLine($"  // default: {defaultText}");

            var json = JsonSerializer.Serialize(values[key], ValueOptions);
            var comma = index == Reference.Length - 1 ? "" : ",";
            sb.AppendLine($"  \"{key}\": {json}{comma}");

            index++;
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<Config>(text, Options);

                if (loaded is not null)
                {
                    Log.Info($"config loaded from {FilePath}");

                    // Upgrade a file written before the settings were documented. Values
                    // are already parsed, so rewriting only adds the comments.
                    if (!text.TrimStart().StartsWith("//"))
                    {
                        loaded.Save();
                        Log.Info("rewrote config with the inline settings reference");
                    }

                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            // A corrupt config should not stop the app starting; fall back to defaults
            // and say so, rather than silently reverting the user's settings.
            Log.Error($"config at {FilePath} could not be read, using defaults", ex);
        }

        var fresh = new Config();
        fresh.Save();
        Log.Info($"wrote default config to {FilePath}");
        return fresh;
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, ToCommentedJson());
        }
        catch (Exception ex)
        {
            Log.Error("could not save config", ex);
        }
    }
}
