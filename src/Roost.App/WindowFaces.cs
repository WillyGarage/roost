using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Roost.Interop;

// WinForms is enabled in this project for the tray icon, which puts System.Drawing in scope
// everywhere. Both namespaces define Brush and Color, and here they always mean WPF's.
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;

namespace Roost.App;

/// <summary>
/// How a window should look in the search list: which application it belongs to, the colour
/// that stands for that application, its icon, and a title with the application's own name
/// trimmed off the end.
///
/// Everything here is cosmetic. A failure anywhere degrades to a plainer row rather than
/// dropping a window the user can see on screen, because a search that hides real windows is
/// worse than a search with a missing icon.
///
/// Lookups are cached per palette instance. The palette re-enumerates every window on every
/// keystroke, and asking Windows for process identity thirty times per character typed is the
/// one thing in that loop expensive enough to feel.
/// </summary>
public sealed class WindowFaces
{
    public sealed record Face(
        string ProcessName,
        string AppName,
        string? ExePath,
        Brush Accent,
        ImageSource? Icon);

    private static readonly Brush FallbackAccent = Frozen("#FF8FA3B8");

    private readonly Dictionary<IntPtr, Face> _byWindow = [];
    private readonly Dictionary<uint, Identity> _byProcess = [];
    private readonly Dictionary<string, ImageSource?> _iconByPath = [];

    private sealed record Identity(string ProcessName, string AppName, string? ExePath, Brush Accent);

    public Face Of(IntPtr hWnd)
    {
        if (_byWindow.TryGetValue(hWnd, out var cached))
            return cached;

        Native.GetWindowThreadProcessId(hWnd, out var processId);

        var identity = IdentityOf(processId);
        var face = new Face(
            identity.ProcessName,
            identity.AppName,
            identity.ExePath,
            identity.Accent,
            IconOf(hWnd, identity));

        _byWindow[hWnd] = face;
        return face;
    }

    // -----------------------------------------------------------------------
    // identity
    // -----------------------------------------------------------------------

    private Identity IdentityOf(uint processId)
    {
        if (_byProcess.TryGetValue(processId, out var cached))
            return cached;

        var processName = "";
        string? exePath = null;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            processName = process.ProcessName;

            // MainModule throws for protected and elevated processes. The window is still
            // perfectly usable, so this is a soft miss: no exe means no icon fallback and
            // no product name, nothing more.
            try
            {
                exePath = process.MainModule?.FileName;
            }
            catch
            {
                exePath = null;
            }
        }
        catch
        {
            // Exiting or inaccessible process.
        }

        var identity = new Identity(
            processName,
            AppNameOf(processName, exePath),
            exePath,
            AccentOf(processName));

        _byProcess[processId] = identity;
        return identity;
    }

    /// <summary>
    /// The name a person would use for the app. The exe's own FileDescription is right far
    /// more often than the process name is ("chrome" is a process, "Google Chrome" is an
    /// app), so it wins when it is readable, with a small table for the cases where it is
    /// missing or unhelpful.
    /// </summary>
    private static string AppNameOf(string processName, string? exePath)
    {
        if (Aliases.TryGetValue(processName.ToLowerInvariant(), out var alias))
            return alias;

        if (exePath is not null)
        {
            try
            {
                var description = FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim();

                // Some installers leave a whole sentence in there. A description longer than
                // a name is not a name.
                if (!string.IsNullOrEmpty(description) && description.Length <= 40)
                    return description;
            }
            catch
            {
                // Unreadable version resource; fall through to the process name.
            }
        }

        return processName.Length > 0 ? processName : "app";
    }

    /// <summary>
    /// Process names whose FileDescription is missing, generic, or worse than the name
    /// everyone already uses.
    /// </summary>
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["code"] = "Visual Studio Code",
        ["code - insiders"] = "VS Code Insiders",
        ["windowsterminal"] = "Windows Terminal",
        ["wt"] = "Windows Terminal",
        ["explorer"] = "File Explorer",
        ["whatsapp"] = "WhatsApp",

        // The desktop WhatsApp ships as a WebView2 host, so its process is named after the
        // view rather than the product.
        ["whatsapp.root"] = "WhatsApp",

        ["docker desktop"] = "Docker Desktop",
        ["slack"] = "Slack",
        ["obsidian"] = "Obsidian",
        ["discord"] = "Discord",
        ["ms-teams"] = "Teams",
        ["teams"] = "Teams",
        ["olk"] = "Outlook",
        ["outlook"] = "Outlook",
        ["spotify"] = "Spotify",
        ["notepad"] = "Notepad",
        ["taskmgr"] = "Task Manager",
        ["devenv"] = "Visual Studio",
        ["zoom"] = "Zoom",
        ["figma"] = "Figma",
        ["notion"] = "Notion",
        ["cursor"] = "Cursor",
        ["signal"] = "Signal",
        ["telegram"] = "Telegram",
        ["thunderbird"] = "Thunderbird",
        ["steam"] = "Steam",
        ["excel"] = "Excel",
        ["winword"] = "Word",
        ["powerpnt"] = "PowerPoint",
        ["onenote"] = "OneNote",
        ["acrobat"] = "Acrobat",
        ["acrord32"] = "Acrobat Reader"
    };

    // -----------------------------------------------------------------------
    // colour
    // -----------------------------------------------------------------------

    /// <summary>
    /// Hand-picked for the apps most likely to be on screen at once, chosen to be
    /// distinguishable from each other first and roughly on-brand second. Everything else
    /// hashes into the same muted palette, which keeps two unknown apps apart without
    /// anyone having to add them here.
    ///
    /// All of them are desaturated: this is a 3px band next to a title, not a highlight.
    /// </summary>
    private static readonly Dictionary<string, Brush> Accents = new()
    {
        ["chrome"] = Frozen("#FF6E9FE0"),
        ["msedge"] = Frozen("#FF4FBFD9"),
        ["firefox"] = Frozen("#FFE0925C"),
        ["obsidian"] = Frozen("#FFA98BE0"),
        ["whatsapp"] = Frozen("#FF5FC08A"),
        ["whatsapp.root"] = Frozen("#FF5FC08A"),
        ["docker desktop"] = Frozen("#FF5FA8DE"),
        ["slack"] = Frozen("#FFD97BA6"),
        ["code"] = Frozen("#FF4E86C7"),
        ["code - insiders"] = Frozen("#FF57B08C"),
        ["cursor"] = Frozen("#FF9AA6B2"),
        ["windowsterminal"] = Frozen("#FFA9C46A"),
        ["wt"] = Frozen("#FFA9C46A"),
        ["powershell"] = Frozen("#FFA9C46A"),
        ["pwsh"] = Frozen("#FFA9C46A"),
        ["cmd"] = Frozen("#FFA9C46A"),
        ["explorer"] = Frozen("#FFDCC05F"),
        ["discord"] = Frozen("#FF8A8FE8"),
        ["ms-teams"] = Frozen("#FF9098D8"),
        ["teams"] = Frozen("#FF9098D8"),
        ["olk"] = Frozen("#FF5F9BC7"),
        ["outlook"] = Frozen("#FF5F9BC7"),
        ["spotify"] = Frozen("#FF4FC07A"),
        ["notepad"] = Frozen("#FF9FB0BF"),
        ["devenv"] = Frozen("#FFB07FD0"),
        ["zoom"] = Frozen("#FF6FA6E8"),
        ["figma"] = Frozen("#FFE07B5F"),
        ["notion"] = Frozen("#FFB8BCC2"),
        ["signal"] = Frozen("#FF6E9FE0"),
        ["telegram"] = Frozen("#FF66B5DE"),
        ["steam"] = Frozen("#FF7F97B8"),
        ["excel"] = Frozen("#FF4FA36A"),
        ["winword"] = Frozen("#FF3F7FD0"),
        ["powerpnt"] = Frozen("#FFD98156"),
        ["onenote"] = Frozen("#FFA97FD0"),
        ["acrobat"] = Frozen("#FFD9736B"),
        ["acrord32"] = Frozen("#FFD9736B")
    };

    private static readonly Brush[] Palette =
    [
        Frozen("#FF6E9FE0"), Frozen("#FF6FC28C"), Frozen("#FFA98BE0"), Frozen("#FFDCA85F"),
        Frozen("#FFDE8296"), Frozen("#FF5FBFC0"), Frozen("#FFE0925C"), Frozen("#FFA9C46A"),
        Frozen("#FFD290D8"), Frozen("#FF8FA3B8")
    ];

    private static Brush AccentOf(string processName)
    {
        if (processName.Length == 0)
            return FallbackAccent;

        var key = processName.ToLowerInvariant();

        if (Accents.TryGetValue(key, out var known))
            return known;

        // Deterministic so an app keeps the same colour from one palette open to the next.
        // Ordinal string hashing is randomised per process in .NET, hence the manual sum.
        var hash = 0;
        foreach (var c in key)
            hash = hash * 31 + c;

        return Palette[Math.Abs(hash) % Palette.Length];
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // -----------------------------------------------------------------------
    // icons
    // -----------------------------------------------------------------------

    /// <summary>
    /// Terminal hosts, which all get the drawn shell icon instead of their own. Windows
    /// Terminal's real icon says "Windows Terminal", which is the least interesting thing
    /// about the window; what is in it is a shell.
    /// </summary>
    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "wt", "openconsole", "conhost", "cmd", "powershell", "pwsh",
        "ubuntu", "wsl", "wslhost", "bash", "mintty", "alacritty", "wezterm-gui", "putty",
        "conemu", "conemu64", "cmder", "hyper", "git-bash"
    };

    private static ImageSource? _shellIcon;

    /// <summary>
    /// A terminal, drawn rather than extracted: a dark rounded window with a green "$_"
    /// prompt. Vector, so it stays crisp at any DPI, and built once.
    /// </summary>
    private static ImageSource ShellIcon()
    {
        if (_shellIcon is not null)
            return _shellIcon;

        var drawing = new DrawingGroup();

        drawing.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1C)),
            new Pen(new SolidColorBrush(Color.FromRgb(0x5A, 0x67, 0x74)), 2),
            new RectangleGeometry(new Rect(1, 1, 30, 30), 5, 5)));

        var prompt = new FormattedText(
            "$_",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            17,
            Brushes.Transparent,
            1.0);

        drawing.Children.Add(new GeometryDrawing(
            new SolidColorBrush(Color.FromRgb(0x7F, 0xD9, 0x63)),
            null,
            prompt.BuildGeometry(new Point(5, 4))));

        var image = new DrawingImage(drawing);
        image.Freeze();

        _shellIcon = image;
        return image;
    }

    private ImageSource? IconOf(IntPtr hWnd, Identity identity)
    {
        if (Terminals.Contains(identity.ProcessName))
            return ShellIcon();

        try
        {
            var handle = Native.GetWindowIcon(hWnd);

            if (handle != IntPtr.Zero)
                return FromHIcon(handle);
        }
        catch
        {
            // Fall through to the exe.
        }

        // Electron and some Win32 apps never set a window icon, so the executable's own
        // icon is the backstop. Cached per exe: every Chrome window would otherwise
        // re-extract the same bitmap.
        if (identity.ExePath is not { } path)
            return null;

        if (_iconByPath.TryGetValue(path, out var cached))
            return cached;

        ImageSource? image = null;

        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);

            if (icon is not null)
                image = FromHIcon(icon.Handle);
        }
        catch
        {
            image = null;
        }

        _iconByPath[path] = image;
        return image;
    }

    /// <summary>
    /// Copies an icon handle into a WPF bitmap. The handle is left alone: window and class
    /// icons belong to the owning application, and the one case where we own it
    /// (ExtractAssociatedIcon) is disposed by its caller.
    /// </summary>
    private static ImageSource? FromHIcon(IntPtr handle)
    {
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    // -----------------------------------------------------------------------
    // titles
    // -----------------------------------------------------------------------

    // Apps overwhelmingly append their own name with a spaced hyphen; the dash variants are
    // there because a handful use a real en or em dash.
    private static readonly string[] Separators = [" - ", " – ", " — "];

    private static readonly Regex TrailingParenthetical =
        new(@"\s*\([^()]*\)\s*$", RegexOptions.Compiled);

    private static readonly Regex TrailingVersion =
        new(@"[\s,]*v?\d+(\.\d+)*\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Drops the application's own name off the end of a window title, so the list reads
    /// "Quarterly plan" rather than "Quarterly plan - Google Chrome" thirty times over.
    ///
    /// Deliberately general rather than a list of apps: split at the last separator, strip a
    /// version number or parenthetical off what follows, and remove it only if what is left
    /// is genuinely this window's application. That covers "- Google Chrome",
    /// "- Obsidian v1.13.7" and every app that has not been thought of, and it will not eat
    /// a real part of a title that happens to look like a suffix.
    /// </summary>
    public static string CleanTitle(string title, Face face)
    {
        var text = title.Trim();

        foreach (var separator in Separators)
        {
            var at = text.LastIndexOf(separator, StringComparison.Ordinal);

            if (at <= 0)
                continue;

            var tail = text[(at + separator.Length)..];

            if (!IsAppSuffix(tail, face))
                continue;

            var head = text[..at].TrimEnd();

            // A window titled only with its app name keeps that name; stripping it would
            // leave an empty row.
            if (head.Length > 0)
                return head;
        }

        return text;
    }

    private static bool IsAppSuffix(string tail, Face face)
    {
        var bare = TrailingVersion.Replace(TrailingParenthetical.Replace(tail.Trim(), ""), "").Trim();

        if (bare.Length == 0)
            return false;

        if (Matches(bare, face.AppName) || Matches(bare, face.ProcessName))
            return true;

        // "Chrome" against an app called "Google Chrome". Long enough to be meant, since a
        // three-letter tail matching the end of a product name is a coincidence.
        return bare.Length >= 5
               && face.AppName.EndsWith(bare, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Matches(string a, string b) =>
        b.Length > 0
        && string.Equals(a.Replace(" ", ""), b.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
}
