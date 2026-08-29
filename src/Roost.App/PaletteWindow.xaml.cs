using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Roost.Interop;

// WinForms is enabled in this project for the tray icon, so disambiguate the WPF types
// whose names it also defines.
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brush = System.Windows.Media.Brush;

namespace Roost.App;

/// <summary>
/// The single window the whole app is driven from. One hotkey opens it, and every desktop
/// operation is a key on the highlighted row: move the active window, go there, create,
/// rename, reorder, delete.
///
/// There is no hidden menu. Every key is printed along the bottom, because a shortcut you
/// have to go looking for is a shortcut you will not use.
/// </summary>
public partial class PaletteWindow : Window
{
    /// <summary>What Enter does on a desktop row.</summary>
    public enum Mode
    {
        /// <summary>Opened with a window captured, so Ctrl/Alt+Enter can move it too. Enter still just goes there.</summary>
        MoveWindow,

        /// <summary>Opened with nothing captured, so there is no window to move. Enter just goes there.</summary>
        SwitchDesktop
    }

    private enum Stage
    {
        /// <summary>The combined desktop-and-window list. Everything starts and returns here.</summary>
        Main,

        /// <summary>Editing one desktop's name in the search box.</summary>
        Rename,

        /// <summary>Choosing where a doomed desktop's windows should go.</summary>
        DeleteChooseTarget,

        /// <summary>Confirming that a window really should be closed.</summary>
        CloseWindowConfirm
    }

    private sealed class Row
    {
        public string Display { get; init; } = "";

        /// <summary>Secondary line used by window results.</summary>
        public string Detail { get; init; } = "";

        private IReadOnlyList<Highlight.Segment>? _titleSegments;
        private IReadOnlyList<Highlight.Segment>? _detailSegments;

        /// <summary><see cref="Display"/> split around the query matches. Defaults to the
        /// whole string unmatched, so rows that are not search results need not set it.</summary>
        public IReadOnlyList<Highlight.Segment> TitleSegments
        {
            get => _titleSegments ??= Highlight.Plain(Display);
            init => _titleSegments = value;
        }

        /// <summary>The same over <see cref="Detail"/>, for matches on the app name.</summary>
        public IReadOnlyList<Highlight.Segment> DetailSegments
        {
            get => _detailSegments ??= Highlight.Plain(Detail);
            init => _detailSegments = value;
        }

        public bool IsWindow { get; init; }

        /// <summary>Set on window rows.</summary>
        public IntPtr WindowHandle { get; init; }

        /// <summary>Per-application colour, on the left band and the application name.</summary>
        public Brush? Accent { get; init; }

        /// <summary>The window's own icon, or null when the app would not give one up.</summary>
        public ImageSource? Icon { get; init; }

        /// <summary>Desktop rows: status words (current, recent, window is here).
        /// Window rows: the name of the desktop the window is on.</summary>
        public string Badge { get; init; } = "";

        /// <summary>Draws the badge as a filled pill: this row is on the current desktop.</summary>
        public bool IsHere { get; init; }

        /// <summary>Window count, bare number, right-aligned in its own column.</summary>
        public string Count { get; init; } = "";

        /// <summary>Set on desktop rows.</summary>
        public Guid? DesktopId { get; init; }

        /// <summary>Set on the create-a-new-desktop row.</summary>
        public string? NewName { get; init; }

        /// <summary>False for informational rows that do nothing when chosen.</summary>
        public bool Selectable { get; init; } = true;

        public int Index { get; init; }
        public int Score { get; set; }
    }

    private readonly DesktopService _desktops;
    private readonly Config _config;
    private readonly AppState _state;
    private readonly Mode _mode;
    private readonly Action<string> _reportError;

    /// <summary>
    /// The window to act on, captured at hotkey time before this palette existed. Doing it
    /// any later would capture the palette itself.
    /// </summary>
    private readonly IntPtr _captured;

    private Stage _stage = Stage.Main;
    private bool _closing;

    /// <summary>Suppresses filtering while the search box is being used for a rename.</summary>
    private bool _suppressFilter;

    /// <summary>The desktop being renamed or deleted.</summary>
    private Guid _subject;

    /// <summary>The window waiting on a close confirmation.</summary>
    private IntPtr _subjectWindow;

    /// <summary>
    /// Windows we have asked to close, hidden from the list from that moment on.
    ///
    /// WM_CLOSE is posted, so the window is still very much alive when the list next
    /// rebuilds — leaving the row there makes a confirmed close look like it did nothing.
    /// An application that refuses (an unsaved document, say) keeps its window and simply
    /// does not show it here again until the palette is reopened, which is the right way
    /// round: the user asked for it to go.
    /// </summary>
    private readonly HashSet<IntPtr> _closedWindows = [];

    private List<Row> _allDesktops = [];
    private Dictionary<Guid, List<IntPtr>> _windowsByDesktop = [];
    private Dictionary<Guid, int> _windowCounts = [];
    private Guid? _currentDesktop;
    private Guid? _capturedWindowDesktop;

    /// <summary>Application identity, colour and icon per window, cached for this palette.</summary>
    private readonly WindowFaces _faces = new();

    private readonly Dictionary<IntPtr, ImageSource?> _previews = [];

    /// <summary>
    /// Bumped on every selection change. A capture that finishes after the selection has
    /// moved on carries a stale generation and is dropped, so the preview can never show
    /// the previous row's window.
    /// </summary>
    private int _previewGeneration;

    /// <summary>
    /// Per-window lookups that are expensive enough to matter in a loop that reruns on every
    /// keystroke: a COM call for the desktop, a pair of regexes for the title. Cleared with
    /// the desktop list, which is re-read after anything that moves a window.
    /// </summary>
    private readonly Dictionary<IntPtr, Guid?> _windowDesktops = [];
    private readonly Dictionary<IntPtr, string> _windowTitles = [];

    /// <summary>
    /// Physical top edge, fixed on first placement and held for the session so the palette
    /// never moves vertically. Negative until it has been settled.
    /// </summary>
    private int _anchorY = -1;

    /// <summary>Width of the banner and the list, chosen from the monitor at open time.</summary>
    private double _mainWidth = 700;

    /// <summary>
    /// Width of the preview panel, or zero when the preview is switched off or this monitor
    /// has no room for one worth looking at.
    /// </summary>
    private double _previewWidth;

    public PaletteWindow(
        DesktopService desktops,
        Config config,
        AppState state,
        Mode mode,
        IntPtr capturedWindow,
        Action<string> reportError)
    {
        InitializeComponent();

        _desktops = desktops;
        _config = config;
        _state = state;
        _mode = mode;
        _captured = capturedWindow;
        _reportError = reportError;

        // Decided once, before anything is measured: every panel's width comes from this and
        // the numbers must not move around underneath a palette that is already on screen.
        ChooseLayoutForMonitor();

        LoadDesktops();
        ShowMainStage(preserveQuery: false);

        PreviewKeyDown += OnKey;

        SizeChanged += (_, _) => KeepOnScreen();

        Deactivated += (_, _) => Cancel();
    }

    // -----------------------------------------------------------------------
    // data
    // -----------------------------------------------------------------------

    /// <summary>
    /// Re-reads desktops, names and window counts. Called on open and after any operation
    /// that changes the list, so what is on screen is never stale.
    /// </summary>
    private void LoadDesktops()
    {
        var desktops = _desktops.List();
        _state.SnapshotNames(desktops);

        // Grouped once, so the counts on each row and the list of windows a delete would
        // relocate are guaranteed to agree with each other.
        _windowsByDesktop = _desktops.GroupWindowsByDesktop();

        // Dropped here rather than only in WindowRows so the per-desktop counts agree with
        // the rows: a window we have just closed should stop being counted immediately.
        foreach (var list in _windowsByDesktop.Values)
            list.RemoveAll(_closedWindows.Contains);

        _windowCounts = _windowsByDesktop.ToDictionary(kv => kv.Key, kv => kv.Value.Count);

        _currentDesktop = _desktops.GetCurrentDesktopId(_captured);

        // Anything derived from where windows live is stale the moment the list is re-read.
        _windowDesktops.Clear();
        _windowTitles.Clear();

        // Just the name, in its own panel. The banner is glanced at, not read.
        CurrentDesktopText.Text = desktops.FirstOrDefault(d => d.Id == _currentDesktop) is { } current
            ? current.DisplayName
            : "";

        _capturedWindowDesktop = _mode == Mode.MoveWindow && _captured != IntPtr.Zero
            ? _desktops.GetWindowDesktopId(_captured)
            : null;

        var recency = Recency();

        _allDesktops = desktops.Select(d => new Row
        {
            DesktopId = d.Id,
            Index = d.Index,
            Display = $"{d.Index + 1}.  {d.DisplayName}",
            Count = CountOn(d.Id).ToString(),
            Badge = BadgeFor(d, recency)
        }).ToList();
    }

    /// <summary>
    /// Where a desktop sorts on an empty query: the one we came from, then recent
    /// destinations in order, then everything else by position.
    ///
    /// The current desktop is pushed out of the recent block entirely. Enter on it does
    /// nothing, so with it sitting on the top row the whole go-back gesture is dead - and
    /// it lands there easily, because leaving a desktop records it and coming back by any
    /// route the palette does not see (Win+Ctrl+arrows, Task View, a taskbar click) leaves
    /// it at the head of the list with you standing on it.
    /// </summary>
    private int GoBackRank(Row row, Dictionary<Guid, int> recency)
    {
        if (row.DesktopId is not { } id || id == _currentDesktop)
            return int.MaxValue;

        if (id == _state.PreviousDesktop)
            return -1;

        return recency.TryGetValue(id, out var rank) ? rank : int.MaxValue;
    }

    private Dictionary<Guid, int> Recency() =>
        _state.RecentDestinations
            .Take(Math.Max(_config.RecentDestinationCount, 0))
            .Select((id, i) => (id, i))
            .ToDictionary(x => x.id, x => x.i);

    private string BadgeFor(VirtualDesktopInfo d, Dictionary<Guid, int> recency)
    {
        var parts = new List<string>(3);

        if (d.Id == _currentDesktop)
            parts.Add("current");

        // Moving a window to where it already is does nothing, and without saying so the
        // tool looks broken when you try it.
        if (_capturedWindowDesktop is not null && d.Id == _capturedWindowDesktop && d.Id != _currentDesktop)
            parts.Add("window is here");

        // "previous" is the go-back target on the top row; "recent" is everything else used
        // lately. Neither says anything useful about the desktop you are already standing on.
        if (d.Id != _currentDesktop)
        {
            if (d.Id == _state.PreviousDesktop)
                parts.Add("previous");
            else if (recency.ContainsKey(d.Id))
                parts.Add("recent");
        }

        return string.Join("  ·  ", parts);
    }

    private string NameOf(Guid id) =>
        _desktops.List().FirstOrDefault(d => d.Id == id)?.DisplayName ?? "that desktop";

    private int CountOn(Guid id) => _windowCounts.TryGetValue(id, out var n) ? n : 0;

    // -----------------------------------------------------------------------
    // stages
    // -----------------------------------------------------------------------

    private void ShowMainStage(bool preserveQuery, Guid? select = null)
    {
        _stage = Stage.Main;

        Query.Visibility = Visibility.Visible;

        if (!preserveQuery)
        {
            _suppressFilter = true;
            Query.Text = "";
            _suppressFilter = false;
        }

        var title = Native.GetWindowTitle(_captured);

        HeaderText.Text = _mode switch
        {
            Mode.MoveWindow when title.Length > 0 => $"Go, taking “{Trim(title, 70)}” along if you like:",
            Mode.MoveWindow => "Go, taking the active app along if you like:",
            _ => "Go to a desktop or window:"
        };

        // Every key, spelled out. This is the only place they are documented in the UI, so
        // it has to be complete rather than tidy.
        var keys = new List<string>();

        keys.Add("type  search desktops, windows and apps");
        keys.Add("Enter  go there");

        if (_mode == Mode.MoveWindow)
        {
            keys.Add("Ctrl+Enter  move app and stay");
            keys.Add("Alt+Enter  move app and follow");
        }

        keys.Add("F2  rename");
        keys.Add("Ctrl+↑ Ctrl+↓  reorder");
        keys.Add("Delete  delete desktop / close window");
        keys.Add("type a new name  create");
        keys.Add("Esc  cancel");

        FooterText.Text = string.Join("      ", keys);

        // Ceiling first, then fill: see PrepareHeight. Doing it the other way round shows a
        // frame of the palette at the wrong height.
        PrepareHeight();

        ApplyFilter(Query.Text);

        if (select is not null)
            SelectDesktop(select.Value);

        Reposition();

        Query.Focus();
        Keyboard.Focus(Query);
    }

    private void ShowRenameStage(Guid desktopId)
    {
        _stage = Stage.Rename;
        _subject = desktopId;

        var current = NameOf(desktopId);

        HeaderText.Text = $"Rename  “{current}”  to:";
        FooterText.Text = "Enter  save      Esc  cancel";

        Query.Visibility = Visibility.Visible;

        // Reuse the search box as the edit field: no new UI, and the caret is already where
        // the user expects to type. Pre-selected so typing replaces the old name.
        _suppressFilter = true;
        Query.Text = current;
        _suppressFilter = false;

        Items.ItemsSource = new List<Row>
        {
            new()
            {
                Selectable = false,
                Display = CountOn(desktopId) == 0
                    ? "This desktop is empty."
                    : $"{CountOn(desktopId)} window(s) here. Renaming does not move anything."
            }
        };

        Query.Focus();
        Keyboard.Focus(Query);
        Query.SelectAll();
    }

    /// <summary>
    /// Deleting always relocates windows somewhere, so the destination is a choice rather
    /// than something to be guessed at. Defaults to the first desktop, which is the usual
    /// answer, and the list is filterable like any other.
    /// </summary>
    private void ShowDeleteStage(Guid desktopId)
    {
        var others = _desktops.List().Where(d => d.Id != desktopId).ToList();

        if (others.Count == 0)
        {
            _reportError("That is the only desktop, so it cannot be deleted.");
            return;
        }

        _stage = Stage.DeleteChooseTarget;
        _subject = desktopId;

        var count = CountOn(desktopId);

        HeaderText.Text = count == 0
            ? $"Delete  “{NameOf(desktopId)}”  (empty).  Enter to confirm:"
            : $"Delete  “{NameOf(desktopId)}”  and move its {count} window(s) to:";

        FooterText.Text = "Enter  delete and move the windows there      " +
                          "↑ ↓  choose      type to filter      Esc  cancel";

        Query.Visibility = Visibility.Visible;

        _suppressFilter = true;
        Query.Text = "";
        _suppressFilter = false;

        ApplyDeleteTargetFilter("");

        Query.Focus();
        Keyboard.Focus(Query);
    }

    /// <summary>
    /// Closing a window is the one irreversible thing the palette can do, so it asks first.
    /// Deleting a desktop does not, because that stage is already a question — it makes you
    /// say where the windows should go, and nothing is lost either way.
    /// </summary>
    private void ShowCloseWindowStage(Row row)
    {
        _stage = Stage.CloseWindowConfirm;
        _subjectWindow = row.WindowHandle;

        HeaderText.Text = $"Close  “{Trim(row.Display, 70)}”?";
        FooterText.Text = "Enter  close it      Esc  keep it";

        // The search box would filter a list that is no longer a list of choices, and a
        // stray keystroke here should not be able to change what is about to be closed.
        Query.Visibility = Visibility.Collapsed;

        var where = row.Badge.Length > 0 ? $" on {row.Badge}" : "";

        Items.ItemsSource = new List<Row>
        {
            new()
            {
                Selectable = false,
                Icon = row.Icon,

                // Accent deliberately left unset: the detail line inherits it when present,
                // and a sentence of explanation in an application's brand colour reads as
                // something clickable. The icon carries the identity here.
                Display = row.Detail.Length > 0 ? $"{row.Detail}{where}" : $"This window{where}",
                Detail = "The application decides what happens next, so anything unsaved " +
                         "will prompt you the way it normally does."
            }
        };

        // Focus has to leave the search box with it hidden, or Enter goes nowhere.
        Items.Focus();
        Keyboard.Focus(Items);
    }

    private void ApplyDeleteTargetFilter(string query)
    {
        query = query.Trim();

        // Positional order, not recency: when choosing where windows should land, "which
        // desktop is where" is the useful mental model, and it keeps the default stable.
        var candidates = _desktops.List().Where(d => d.Id != _subject).ToList();

        var rows = new List<Row>();

        foreach (var d in candidates)
        {
            if (query.Length > 0 && FuzzyScore(d.DisplayName, query) < 0)
                continue;

            rows.Add(new Row
            {
                DesktopId = d.Id,
                Index = d.Index,
                Display = $"{d.Index + 1}.  {d.DisplayName}",
                Count = CountOn(d.Id).ToString(),
                Badge = d.Id == _currentDesktop ? "current" : ""
            });
        }

        Items.ItemsSource = rows;

        if (rows.Count > 0)
            Items.SelectedIndex = 0;
    }

    // -----------------------------------------------------------------------
    // filtering
    // -----------------------------------------------------------------------

    /// <summary>
    /// The one list: every desktop and every open window together. An empty query shows
    /// desktops first (recent destinations on top, so "hotkey, Enter" is still a
    /// return-to-previous toggle) and then all windows in Z order. A query ranks both kinds
    /// by score, so typing "comm" surfaces the Comm desktop and everything on it, and
    /// "chrome plan" finds the Chrome window called Quarterly plan.
    ///
    /// Windows are re-enumerated on every edit so closed windows disappear and changing
    /// page titles are searched as they are now, not as they were when the palette opened.
    /// Window counts are small enough that this needs no debounce.
    /// </summary>
    private void ApplyFilter(string query)
    {
        query = query.Trim();

        // Terms are ANDed and each may land on the title, the application name or the
        // desktop name, so "obs ammi" and "ammi obs" both find the Obsidian window called
        // Ammi, and "comm slack" finds the Slack window on the Comm desktop. Order-free
        // because nobody remembers which facet they filtered by first.
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var selectedHandle = (Items.SelectedItem as Row)?.WindowHandle ?? IntPtr.Zero;

        List<Row> rows;

        if (terms.Length == 0)
        {
            var recency = Recency();

            rows = _allDesktops
                .OrderBy(r => GoBackRank(r, recency))
                .ThenBy(r => r.Index)
                .ToList();

            rows.AddRange(WindowRows(terms));
        }
        else
        {
            rows = [];

            foreach (var row in _allDesktops)
            {
                var score = DesktopScore(NameFromDisplay(row.Display), terms);
                if (score < 0)
                    continue;

                row.Score = score;
                rows.Add(row);
            }

            rows.AddRange(WindowRows(terms));

            // Desktops outrank windows on a tied score: acting on a desktop is the primary
            // gesture, and a desktop named for a project should beat a window that merely
            // mentions it.
            rows = rows.OrderByDescending(r => r.Score).ThenBy(r => r.IsWindow).ThenBy(r => r.Index).ToList();

            var exact = _allDesktops.Any(r =>
                string.Equals(NameFromDisplay(r.Display), query, StringComparison.OrdinalIgnoreCase));

            if (!exact)
                rows.Add(new Row
                {
                    NewName = query,
                    Index = int.MaxValue,
                    Display = $"Create desktop  “{query}”",
                    Badge = _config.InsertNewDesktopAfterCurrent ? "new  ·  after current" : "new"
                });
        }

        Items.ItemsSource = rows;

        if (rows.Count == 0)
        {
            Items.SelectedIndex = -1;
            return;
        }

        // Typing more letters keeps a chosen window chosen while the ranking shifts around
        // it; only when it drops out entirely does the selection snap back to the best match.
        var keep = selectedHandle == IntPtr.Zero
            ? -1
            : rows.FindIndex(r => r.WindowHandle == selectedHandle);

        Items.SelectedIndex = keep >= 0 ? keep : 0;
        Items.ScrollIntoView(rows[Items.SelectedIndex]);
    }

    /// <summary>All terms must land somewhere in the desktop's name; the score is the sum,
    /// so more of the name matched means higher up the combined list.</summary>
    private static int DesktopScore(string name, string[] terms)
    {
        var total = 0;

        foreach (var term in terms)
        {
            var score = FuzzyScore(name, term);
            if (score < 0)
                return -1;

            total += score;
        }

        return total;
    }

    /// <summary>Every open window that satisfies the query, in Z order, unsorted.</summary>
    private List<Row> WindowRows(string[] terms)
    {
        var desktops = _desktops.List().ToDictionary(d => d.Id);
        var current = _desktops.GetCurrentDesktopId(_captured);
        var rows = new List<Row>();
        var zOrder = 0;

        foreach (var hWnd in Native.GetUserWindows())
        {
            Native.GetWindowThreadProcessId(hWnd, out var processId);

            // The palette and Help window are navigation surfaces, not destinations.
            if (processId == (uint)Environment.ProcessId)
                continue;

            if (_closedWindows.Contains(hWnd))
                continue;

            // Which desktop a window is on is a COM round trip per window, and this loop runs
            // on every keystroke. Cached for the life of the list, which is re-read whenever
            // anything actually moves.
            if (!_windowDesktops.TryGetValue(hWnd, out var desktopId))
                _windowDesktops[hWnd] = desktopId = _desktops.GetWindowDesktopId(hWnd);

            if (desktopId is null || !desktops.TryGetValue(desktopId.Value, out var desktop))
                continue;

            // On the current desktop a cloaked window is a suspended ghost. On every
            // other desktop cloaking is simply how Windows keeps the real window hidden.
            if (desktopId == current && Native.IsCloaked(hWnd) != 0)
                continue;

            var face = _faces.Of(hWnd);

            // Searched as displayed. Matching the raw title would highlight text that is
            // not on screen, and would let a query hit an app-name suffix that has just
            // been trimmed off every row in the list.
            if (!_windowTitles.TryGetValue(hWnd, out var title))
                _windowTitles[hWnd] = title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);

            if (!Matches(title, face.AppName, desktop.DisplayName, terms,
                    out var titleHits, out var appHits, out var score))
                continue;

            rows.Add(new Row
            {
                IsWindow = true,
                WindowHandle = hWnd,
                DesktopId = desktopId,
                Display = title,
                Detail = face.AppName,
                Accent = face.Accent,
                Icon = face.Icon,
                Badge = desktop.DisplayName,
                IsHere = desktopId == current,
                TitleSegments = Highlight.Split(title, titleHits),
                DetailSegments = Highlight.Split(face.AppName, appHits),
                Index = zOrder++,
                Score = score
            });
        }

        return rows;
    }

    /// <summary>
    /// Whether a window satisfies every search term, and how well. A term counts if it
    /// appears in the title, in the application name, or in the name of the desktop the
    /// window is on, which is what makes "obs ammi" work — one term identifies the app,
    /// the other the document, in either order — and lets "comm" pull up everything
    /// sitting on the Comm desktop.
    ///
    /// Title hits score an order of magnitude above app hits, and desktop-name hits sit
    /// below both. A word in the title is what was literally asked for; the app or desktop
    /// name only narrows a category, so a row that matched entirely on those should never
    /// outrank one that matched on what it says.
    /// </summary>
    private static bool Matches(
        string title,
        string appName,
        string desktopName,
        string[] terms,
        out List<(int Start, int End)> titleHits,
        out List<(int Start, int End)> appHits,
        out int score)
    {
        titleHits = [];
        appHits = [];
        score = 0;

        foreach (var term in terms)
        {
            var inTitle = title.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            var inApp = appName.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            var inDesktop = desktopName.IndexOf(term, StringComparison.OrdinalIgnoreCase);

            if (inTitle < 0 && inApp < 0 && inDesktop < 0)
                return false;

            if (inTitle >= 0)
                Highlight.Occurrences(titleHits, title, term);

            if (inApp >= 0)
                Highlight.Occurrences(appHits, appName, term);

            score += inTitle switch
            {
                0 => 9_000,
                > 0 => 7_000 - Math.Min(inTitle, 200) * 10,
                _ => inApp switch
                {
                    0 => 900,
                    > 0 => 700,
                    _ => inDesktop == 0 ? 500 : 400
                }
            };
        }

        // Shorter titles win ties, so "co" prefers "Comm" over "Competitor Ads roadmap".
        score -= title.Length;
        return true;
    }

    // -----------------------------------------------------------------------
    // preview
    // -----------------------------------------------------------------------

    /// <summary>Gap between the list and the preview. Matches the preview panel's left margin.</summary>
    private const double PanelGap = 10;

    /// <summary>Root grid margin on both sides: the room the drop shadows fall into.</summary>
    private const double ShadowRoom = 28;

    /// <summary>How much of the monitor to leave clear either side of the palette.</summary>
    private const double ScreenMargin = 48;

    /// <summary>Narrower than this and a preview is too small to tell two windows apart.</summary>
    private const double MinPreviewWidth = 300;

    /// <summary>
    /// Sizes the panels to the monitor the palette is about to open on, rather than to one
    /// fixed set of numbers that happens to suit a wide desktop display. A laptop panel gets
    /// a narrower list and whatever preview is left over; a monitor with no room for a
    /// useful preview gets none at all instead of one running off the right-hand edge.
    ///
    /// Decided once per palette. The window is then that wide for its whole life, preview
    /// showing or not: the preview fades in and out of the space reserved for it, which is
    /// opacity on the render thread rather than a resize the window manager has to agree to
    /// and composite on its own schedule.
    /// </summary>
    private void ChooseLayoutForMonitor()
    {
        var screen = _captured != IntPtr.Zero
            ? System.Windows.Forms.Screen.FromHandle(_captured)
            : System.Windows.Forms.Screen.PrimaryScreen;

        var area = screen?.WorkingArea ?? System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;

        // The working area is physical pixels and these are WPF units, so the same laptop
        // panel at 100% and at 150% gets genuinely different answers, which is the point.
        var available = area.Width / Native.GetMonitorScale(_captured) - ShadowRoom - ScreenMargin;

        // 700 is as wide as a list of window titles wants to be; past that the eye has to
        // travel for the desktop badge on the right. Below it, take what the monitor gives.
        _mainWidth = Math.Max(340, Math.Min(700, available));

        var spare = available - _mainWidth - PanelGap;

        _previewWidth = _config.ShowWindowPreview && spare >= MinPreviewWidth
            ? Math.Min(900, spare)
            : 0;

        Banner.Width = _mainWidth;
        MainPanel.Width = _mainWidth;
        PreviewPanel.Width = Math.Max(1, _previewWidth);

        Width = ShadowRoom + _mainWidth + (_previewWidth > 0 ? PanelGap + _previewWidth : 0);
    }

    private static readonly Duration FadeTime = new(TimeSpan.FromMilliseconds(170));

    private static void Fade(UIElement element, double to)
    {
        if (Math.Abs(element.Opacity - to) < 0.01)
            return;

        // Stop rather than hold, with the real value assigned on completion: a held
        // animation keeps ownership of the property and later assignments do nothing.
        var fade = new DoubleAnimation(to, FadeTime) { FillBehavior = FillBehavior.Stop };

        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = to;
        };

        element.BeginAnimation(OpacityProperty, fade);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    /// <summary>
    /// Captures the highlighted window off the UI thread, because PrintWindow is a
    /// synchronous message into another process and an unresponsive app would otherwise
    /// freeze the palette mid-keystroke. Results are cached, so walking back up the list is
    /// instant and a window is never captured twice.
    ///
    /// The panel itself fades with the selection: visible over a window row, gone over a
    /// desktop row. Opacity only, never layout — the column keeps its place so the list
    /// never reflows as the selection walks across mixed rows.
    /// </summary>
    private void UpdatePreview()
    {
        var generation = ++_previewGeneration;

        var handle = _stage == Stage.Main && Items.SelectedItem is Row { IsWindow: true } row
            ? row.WindowHandle
            : IntPtr.Zero;

        var wanted = handle != IntPtr.Zero && _previewWidth > 0;

        PreviewPanel.IsHitTestVisible = wanted;
        Fade(PreviewPanel, wanted ? 1 : 0);

        if (!wanted)
            return;

        if (_previews.TryGetValue(handle, out var cached))
        {
            ShowPreview(cached, generation);
            return;
        }

        var capture = Math.Max(480, (int)(_previewWidth * 1.6));

        // Leave whatever is on screen alone until the new capture lands. Blanking first
        // makes arrowing down the list flicker through empty boxes.
        Task.Run(() =>
        {
            // Enough pixels to fill the panel at 150% scaling without being upscaled and
            // blurred, and no more: this is held in memory for every row visited.
            var image = WindowPreview.Capture(handle, capture);

            Dispatcher.BeginInvoke(() =>
            {
                _previews[handle] = image;
                ShowPreview(image, generation);
            });
        });
    }

    private void ShowPreview(ImageSource? image, int generation)
    {
        if (generation != _previewGeneration || _closing)
            return;

        PreviewImage.Source = image;
        PreviewImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewEmpty.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Strips the leading "12.  " position prefix so filtering matches names only.</summary>
    private static string NameFromDisplay(string display)
    {
        var dot = display.IndexOf('.');
        return dot < 0 ? display : display[(dot + 1)..].Trim();
    }

    /// <summary>
    /// Prefix beats substring beats subsequence, with shorter names winning ties so "co"
    /// prefers "Code" over "Client Projects". Returns -1 for no match.
    /// </summary>
    private static int FuzzyScore(string text, string query)
    {
        if (query.Length == 0)
            return 0;

        var t = text.ToLowerInvariant();
        var q = query.ToLowerInvariant();

        if (t == q)
            return 10_000;

        if (t.StartsWith(q, StringComparison.Ordinal))
            return 9_000 - t.Length;

        var at = t.IndexOf(q, StringComparison.Ordinal);
        if (at >= 0)
            return 7_000 - at * 10 - t.Length;

        var cursor = 0;
        var first = -1;

        foreach (var c in q)
        {
            var found = t.IndexOf(c, cursor);
            if (found < 0)
                return -1;

            if (first < 0)
                first = found;

            cursor = found + 1;
        }

        return 4_000 - (cursor - first - q.Length) * 10 - first;
    }

    // -----------------------------------------------------------------------
    // input
    // -----------------------------------------------------------------------

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressFilter)
            return;

        switch (_stage)
        {
            case Stage.Main:
                ApplyFilter(Query.Text);
                break;

            case Stage.DeleteChooseTarget:
                ApplyDeleteTargetFilter(Query.Text);
                break;
        }
    }

    /// <summary>
    /// The window reserves space for the preview column even when nothing is drawn there,
    /// and a transparent WPF background still swallows clicks. Without this, clicking beside
    /// the palette would neither dismiss it nor reach the application underneath.
    /// </summary>
    private void OnBackgroundClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Root))
            Cancel();
    }

    private void OnItemClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is null)
            return;

        if (Items.SelectedItem is not Row { Selectable: true })
            return;

        e.Handled = true;

        if (_stage == Stage.DeleteChooseTarget)
        {
            CommitDelete();
        }
        else if (_stage == Stage.Main)
        {
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            Confirm(alt ? ConfirmAction.MoveAndFollow : ctrl ? ConfirmAction.MoveAndStay : ConfirmAction.Go);
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        // WPF reports any Alt+key combination as Key.System and puts the real key in
        // SystemKey. Comparing against e.Key directly means every Alt binding silently
        // never fires, which is exactly how Alt+Enter and Alt+Delete were both dead.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Escape means "back one step", and only closes from the desktop list. That makes
        // renaming and deleting safe to back out of.
        if (key == Key.Escape)
        {
            e.Handled = true;

            switch (_stage)
            {
                case Stage.Main:
                    Cancel();
                    break;

                case Stage.CloseWindowConfirm:
                    // Backing out of a confirmation should leave the list exactly as it was,
                    // query and highlight included, or changing your mind costs you the
                    // search you typed to find the window in the first place.
                    var keep = _subjectWindow;
                    ShowMainStage(preserveQuery: true);
                    SelectWindow(keep);
                    break;

                default:
                    ShowMainStage(preserveQuery: false, select: _subject);
                    break;
            }

            return;
        }

        if (key is Key.Up or Key.Down or Key.PageUp or Key.PageDown && !ctrl)
        {
            // Reordering owns Ctrl+arrows; plain arrows always move the selection.
            e.Handled = true;
            MoveSelection(key switch
            {
                Key.Up => -1,
                Key.Down => 1,
                Key.PageUp => -8,
                _ => 8
            });
            return;
        }

        switch (_stage)
        {
            case Stage.Main:
                OnMainKey(e, key, ctrl, alt);
                break;

            case Stage.Rename:
                if (key == Key.Enter)
                {
                    e.Handled = true;
                    CommitRename();
                }
                break;

            case Stage.DeleteChooseTarget:
                if (key == Key.Enter)
                {
                    e.Handled = true;
                    CommitDelete();
                }
                break;

            case Stage.CloseWindowConfirm:
                if (key == Key.Enter)
                {
                    e.Handled = true;
                    CommitCloseWindow();
                }
                break;
        }
    }

    private void OnMainKey(KeyEventArgs e, Key key, bool ctrl, bool alt)
    {
        // Window rows carry the id of the desktop they sit on, so rename, delete and
        // reorder must check the row's kind and not just the presence of an id: F2 on a
        // window would otherwise rename the desktop underneath it, which nobody asked for.
        var desktop = Items.SelectedItem is Row { IsWindow: false } r ? r : null;

        switch (key)
        {
            case Key.Enter:
                e.Handled = true;
                Confirm(alt ? ConfirmAction.MoveAndFollow : ctrl ? ConfirmAction.MoveAndStay : ConfirmAction.Go);
                break;

            case Key.F2 when desktop?.DesktopId is { } toRename:
                e.Handled = true;
                ShowRenameStage(toRename);
                break;

            // Delete acts on the highlighted row: a desktop goes to the where-do-the-windows-
            // go stage, a window goes to a confirmation.
            //
            // Bare Delete, not Alt+Delete, which means it collides with forward-delete in
            // the search box. QueryTakesDelete settles that: the box wins only when there is
            // actually something to its right to delete, which is the one case where the
            // keystroke would have done anything there. Type a filter and the caret sits at
            // the end, so Delete does what the footer says.
            case Key.Delete when !QueryTakesDelete() && Items.SelectedItem is Row { IsWindow: true } window:
                e.Handled = true;
                ShowCloseWindowStage(window);
                break;

            case Key.Delete when !QueryTakesDelete() && desktop?.DesktopId is { } toDelete:
                e.Handled = true;
                ShowDeleteStage(toDelete);
                break;

            case Key.Up when ctrl && desktop?.DesktopId is { } up:
                e.Handled = true;
                Reorder(up, -1);
                break;

            case Key.Down when ctrl && desktop?.DesktopId is { } down:
                e.Handled = true;
                Reorder(down, +1);
                break;
        }
    }

    /// <summary>
    /// Whether the search box has a use for Delete right now: something selected, or text to
    /// the right of the caret. If not, forward-delete would be a no-op there and the key
    /// belongs to the highlighted row instead.
    /// </summary>
    private bool QueryTakesDelete() =>
        Query.Visibility == Visibility.Visible
        && (Query.SelectionLength > 0 || Query.CaretIndex < Query.Text.Length);

    private void MoveSelection(int delta)
    {
        var count = Items.Items.Count;
        if (count == 0)
            return;

        // Skip past informational rows so the selection never lands somewhere inert.
        var next = Math.Clamp(Items.SelectedIndex + delta, 0, count - 1);

        if (Items.Items[next] is Row { Selectable: false })
            return;

        Items.SelectedIndex = next;
        Items.ScrollIntoView(Items.Items[next]);
    }

    private static T? FindAncestor<T>(DependencyObject? from) where T : DependencyObject
    {
        while (from is not null and not T)
            from = System.Windows.Media.VisualTreeHelper.GetParent(from);

        return from as T;
    }

    // -----------------------------------------------------------------------
    // actions
    // -----------------------------------------------------------------------

    private void OpenSelectedWindow()
    {
        if (_closing || Items.SelectedItem is not Row { IsWindow: true } row)
            return;

        // The live filter normally removes closed windows. Check once more before hiding
        // so a close between the last keystroke and Enter can be repaired in place.
        if (!Native.IsWindow(row.WindowHandle) || Native.GetWindowTitle(row.WindowHandle).Length == 0)
        {
            _reportError("That window closed while it was selected.");
            ApplyFilter(Query.Text);
            return;
        }

        _closing = true;
        Hide();

        try
        {
            if (_desktops.FocusWindow(row.WindowHandle, out var target, out var error))
                RecordDeparture(target);
            else
                _reportError(error ?? "Could not focus that window.");
        }
        catch (Exception ex)
        {
            Log.Error("unexpected failure focusing a search result", ex);
            _reportError($"Something went wrong: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    /// <summary>What Enter/Ctrl+Enter/Alt+Enter does on the desktop list.</summary>
    private enum ConfirmAction
    {
        /// <summary>Just go there, moving nothing. Enter.</summary>
        Go,

        /// <summary>Move the captured window there and stay put. Ctrl+Enter.</summary>
        MoveAndStay,

        /// <summary>Move the captured window there and follow it. Alt+Enter.</summary>
        MoveAndFollow
    }

    /// <summary>Enter/Ctrl+Enter/Alt+Enter on the desktop list: go, move-and-stay, or
    /// move-and-follow. Also handles create when the row is a new name.</summary>
    private void Confirm(ConfirmAction action)
    {
        if (_closing || Items.SelectedItem is not Row row || !row.Selectable)
            return;

        if (row.NewName is not null)
        {
            CreateAndUse(row.NewName, action);
            return;
        }

        // A window row: Enter goes to it. With a move modifier the row stands in for the
        // desktop it lives on — Ctrl/Alt+Enter sends the captured window to join it, which
        // is the same gesture as on a desktop row, just aimed by example.
        if (row.IsWindow && (action == ConfirmAction.Go || _mode != Mode.MoveWindow || _captured == IntPtr.Zero))
        {
            OpenSelectedWindow();
            return;
        }

        if (row.DesktopId is not { } target)
            return;

        if (_mode == Mode.MoveWindow && _captured != IntPtr.Zero && action != ConfirmAction.Go)
            MoveAndClose(target, follow: action == ConfirmAction.MoveAndFollow);
        else
            SwitchAndClose(target);
    }

    /// <summary>
    /// Remembers the desktop we are leaving so it floats to the top of the list next time
    /// the palette opens. That makes the very next "hotkey, Enter" a return to where we
    /// just were, the way Alt+Tab returns to the previous window. Recorded for every action
    /// that lands us on a different desktop: go, move-and-follow, and create-and-go.
    /// </summary>
    private void RecordDeparture(Guid target)
    {
        if (_currentDesktop is { } from && from != target)
            _state.RecordDeparture(from, _config.RecentDestinationCount);
    }

    /// <summary>
    /// Keeps the view on the desktop we are on after a move-and-stay. Delegates to
    /// DesktopService.HoldForegroundOn, which must run while the palette still owns the
    /// foreground, i.e. after Hide but before Close.
    /// </summary>
    private void StayPut()
    {
        if (_currentDesktop is { } here)
            _desktops.HoldForegroundOn(here, exclude: _captured);
    }

    /// <summary>
    /// Hides and acts while this window still owns the foreground. Switching depends on
    /// that: DesktopService.SwitchTo has to claim the foreground on the destination to stop
    /// the previously focused window pulling us back, and Windows only honours that from
    /// the process that currently has it. Closing first would surrender the right too soon.
    /// The same ownership is what lets a move-and-stay anchor the source desktop via
    /// <see cref="StayPut"/> before closing.
    /// </summary>
    private void MoveAndClose(Guid target, bool follow)
    {
        _closing = true;
        Hide();

        try
        {
            // Already there: moving would be a no-op, so honour the follow-or-stay intent
            // rather than reporting a success that changed nothing.
            if (_capturedWindowDesktop == target)
            {
                if (follow)
                {
                    if (_currentDesktop != target)
                    {
                        if (_desktops.SwitchTo(target, out var goError))
                            RecordDeparture(target);
                        else
                            _reportError(goError ?? "Could not switch desktops.");
                    }
                }
                else if (target != _currentDesktop)
                {
                    // The window already lives on another desktop and we are staying put;
                    // anchor the view here so closing does not chase the window over.
                    StayPut();
                }

                return;
            }

            if (_desktops.MoveWindow(_captured, target, follow, out var moveError))
            {
                _state.RecordDestination(target, _config.RecentDestinationCount);

                if (follow)
                    RecordDeparture(target);
                else
                    StayPut();
            }
            else
            {
                _reportError(moveError ?? "Could not move the window.");
            }
        }
        catch (Exception ex)
        {
            Log.Error("unexpected failure moving a window", ex);
            _reportError($"Something went wrong: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    private void SwitchAndClose(Guid target)
    {
        _closing = true;
        Hide();

        try
        {
            if (_desktops.SwitchTo(target, out var error))
                RecordDeparture(target);
            else
                _reportError(error ?? "Could not switch desktops.");
        }
        catch (Exception ex)
        {
            Log.Error("unexpected failure switching desktops", ex);
            _reportError($"Something went wrong: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    private void CreateAndUse(string name, ConfirmAction action)
    {
        _closing = true;
        Hide();

        try
        {
            if (!_desktops.CreateDesktop(
                    name, _config.InsertNewDesktopAfterCurrent, out var created, out var createError))
            {
                _reportError(createError ?? "Could not create the desktop.");
                return;
            }

            _state.RecordCreated(created);
            _state.SnapshotNames(_desktops.List());

            if (_mode == Mode.MoveWindow && _captured != IntPtr.Zero && action != ConfirmAction.Go)
            {
                var follow = action == ConfirmAction.MoveAndFollow;

                if (_desktops.MoveWindow(_captured, created, follow, out var moveError))
                {
                    _state.RecordDestination(created, _config.RecentDestinationCount);

                    if (follow)
                        RecordDeparture(created);
                    else
                        StayPut();
                }
                else
                {
                    _reportError(moveError ?? "Could not move the window.");
                }
            }
            else if (_desktops.SwitchTo(created, out var switchError))
            {
                RecordDeparture(created);
            }
            else
            {
                _reportError(switchError ?? "Could not switch to the new desktop.");
            }
        }
        catch (Exception ex)
        {
            Log.Error("unexpected failure creating a desktop", ex);
            _reportError($"Something went wrong: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// Reorder in place, staying open. The list rebuilds immediately with the moved desktop
    /// still selected, so repeated presses walk it along visibly.
    /// </summary>
    private void Reorder(Guid desktopId, int delta)
    {
        var position = _desktops.List().FirstOrDefault(d => d.Id == desktopId)?.Index;

        if (position is null)
            return;

        var wanted = position.Value + delta;

        if (wanted < 0 || wanted >= _desktops.List().Count)
            return; // already at the end; silently ignore rather than flash an error

        if (!_desktops.ReorderDesktop(desktopId, wanted, out var error))
        {
            _reportError(error ?? "Could not reorder the desktop.");
            return;
        }

        LoadDesktops();
        ShowMainStage(preserveQuery: true, select: desktopId);
    }

    private void CommitRename()
    {
        var name = Query.Text.Trim();

        if (name.Length == 0)
        {
            _reportError("A desktop name cannot be empty.");
            return;
        }

        if (!_desktops.RenameDesktop(_subject, name, out var error))
        {
            _reportError(error ?? "Could not rename the desktop.");
            return;
        }

        LoadDesktops();
        _state.SnapshotNames(_desktops.List());
        ShowMainStage(preserveQuery: false, select: _subject);
    }

    private void CommitDelete()
    {
        if (Items.SelectedItem is not Row { DesktopId: { } fallback })
        {
            _reportError("Choose a desktop for the windows to move to.");
            return;
        }

        var deleted = _subject;
        var name = NameOf(deleted);

        if (!_desktops.DeleteDesktop(deleted, fallback, out var error))
        {
            _reportError(error ?? "Could not delete the desktop.");
            ShowMainStage(preserveQuery: false, select: deleted);
            return;
        }

        Log.Info($"deleted \"{name}\" from the palette, windows moved to \"{NameOf(fallback)}\"");

        // Drop it from recents so a deleted desktop cannot sit at the top of the list.
        _state.RecentDestinations.Remove(deleted);

        if (_state.PreviousDesktop == deleted)
            _state.PreviousDesktop = null;

        if (_state.LastCreatedDesktop == deleted)
            _state.LastCreatedDesktop = null;

        _state.Save();

        LoadDesktops();
        ShowMainStage(preserveQuery: false, select: fallback);
    }

    private void CommitCloseWindow()
    {
        var target = _subjectWindow;
        var title = Native.GetWindowTitle(target);

        if (!Native.IsWindow(target))
        {
            _reportError("That window had already closed.");
        }
        else if (Native.CloseWindow(target))
        {
            Log.Info($"asked \"{Trim(title, 60)}\" to close");
            _closedWindows.Add(target);

            // The preview outlives the window it was captured from, and showing a picture of
            // something that is on its way out is worse than showing nothing.
            _previews.Remove(target);
        }
        else
        {
            _reportError($"Windows would not pass the close on to “{Trim(title, 50)}”.");
            Log.Warn($"PostMessage(WM_CLOSE) failed for \"{title}\"");
        }

        // Straight back to the list rather than closing the palette: clearing a desktop is
        // usually several windows, not one, and the row for this one is already gone.
        LoadDesktops();
        ShowMainStage(preserveQuery: true);
    }

    private void SelectWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || Items.ItemsSource is not IEnumerable<Row> rows)
            return;

        var list = rows.ToList();
        var at = list.FindIndex(r => r.IsWindow && r.WindowHandle == hWnd);

        if (at < 0)
            return;

        Items.SelectedIndex = at;
        Items.ScrollIntoView(list[at]);
    }

    private void SelectDesktop(Guid id)
    {
        if (Items.ItemsSource is not IEnumerable<Row> rows)
            return;

        var list = rows.ToList();

        // Window rows carry their desktop's id too; this must land on the desktop row itself.
        var at = list.FindIndex(r => !r.IsWindow && r.DesktopId == id);

        if (at < 0)
            return;

        Items.SelectedIndex = at;
        Items.ScrollIntoView(list[at]);
    }

    /// <summary>
    /// Marks the palette as closing however the close was started.
    ///
    /// <see cref="Cancel"/> guards on <see cref="_closing"/>, but only the paths that go
    /// through this class were setting it. Pressing the hotkey a second time closes the
    /// palette from the App instead, and that Close raises Deactivated part way through,
    /// which called Cancel, which saw a flag still false and called Close again — on a
    /// window already closing, which throws. The user saw "Something went wrong" from the
    /// tray for pressing the hotkey twice.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    private void Cancel()
    {
        if (_closing)
            return;

        _closing = true;

        // Hand focus back to where the user was, so cancelling is a true no-op.
        if (_captured != IntPtr.Zero)
            Native.SetForegroundWindow(_captured);

        Close();
    }

    // -----------------------------------------------------------------------
    // sizing and placement
    // -----------------------------------------------------------------------

    /// <summary>
    /// Caps the list at what the monitor can actually display, so it grows to show every
    /// desktop when there is room and scrolls when there is not.
    ///
    /// Called before the list is filled, never after. The palette is a layered window and
    /// every intermediate size it is laid out at gets composited, so a pass that measures
    /// the list uncapped and then trims it is not an implementation detail: it is a frame of
    /// the palette hanging off the bottom of the screen followed by a frame of it snapping
    /// back. Fixing the ceiling first means the fill produces one size, which is the one
    /// that stays.
    /// </summary>
    private void PrepareHeight()
    {
        var reference = _captured != IntPtr.Zero
            ? _captured
            : new System.Windows.Interop.WindowInteropHelper(this).Handle;

        var screen = reference != IntPtr.Zero
            ? System.Windows.Forms.Screen.FromHandle(reference)
            : System.Windows.Forms.Screen.PrimaryScreen;

        var area = screen?.WorkingArea ?? System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;

        // Working area is in physical pixels; the list's MaxHeight is in WPF units. Ask the
        // monitor for its scale rather than reading WPF's, which is only correct once the
        // window is actually on that monitor.
        var scale = Native.GetMonitorScale(reference);

        // Everything the palette is allowed to occupy sits below its top edge, which is
        // pinned for the session. Budgeting against the whole screen instead would let a
        // window search grow past the bottom and have to be shoved back up, which is a
        // vertical hop in the middle of a sideways slide.
        var top = _anchorY >= 0 ? _anchorY : area.Top;
        var budget = (area.Bottom - top) / scale - 20;

        // Everything the window occupies beyond the list is chrome: banner, header, search
        // box, footer, panel padding and the drop shadows' room.
        //
        // Added up from the elements rather than taken as (window height - list height),
        // which is what this used to do and is wrong on a window with SizeToContent. The
        // window's own ActualHeight trails its content by a dispatcher cycle, so right after
        // Show() it reports a height from before the list was filled. Subtracting a tall
        // list from a short window clamps at zero, the list is then handed the entire screen
        // as its ceiling, and the finished palette stands exactly one chrome taller than the
        // monitor. On a 4K panel at 150% that was 98px hanging off the bottom with the
        // window already shoved flush against the top edge.
        //
        // Every term below comes from UpdateLayout, which is synchronous and has settled.
        // Root is a two-row grid: the banner, then the list panel beside the preview.
        UpdateLayout();

        var listChrome = Math.Max(MainPanel.ActualHeight - Items.ActualHeight, 0);

        var chrome = Root.Margin.Top + Root.Margin.Bottom
                     + Banner.ActualHeight + Banner.Margin.Bottom
                     + listChrome;

        Items.MaxHeight = Math.Max(160, budget - chrome);

        // Only the pass that runs against a window on screen is worth recording. The one in
        // the constructor measures a window that does not exist yet and reports zeroes.
        if (IsVisible)
            Log.Info($"palette height: budget {budget:F0}, chrome {chrome:F0} " +
                     $"(banner {Banner.ActualHeight:F0}, panel {listChrome:F0}), " +
                     $"list ceiling {Items.MaxHeight:F0}, scale {scale:F2}");

        // The preview sizes itself to its picture, so a tall portrait window would otherwise
        // make it the tallest thing on screen. Cap it at the list panel it sits next to,
        // predicted from the cap just set rather than measured, so this does not cost a pass.
        PreviewPanel.MaxHeight = Math.Max(120, listChrome + Items.MaxHeight);
    }

    /// <summary>
    /// Settles the palette at its final size and puts it back in the middle of the monitor.
    ///
    /// Called once, after the list has been filled and with the height ceiling already in
    /// place, so the single layout pass it forces produces the size the palette keeps. The
    /// move happens in the same message, which is what stops the new height and the new
    /// position from landing as two separate twitches.
    /// </summary>
    private void Reposition()
    {
        if (!IsVisible)
            return;

        UpdateLayout();
        CentreOn(_captured);
    }

    /// <summary>
    /// Nudges the palette up if its bottom edge has gone off the screen, and no further.
    ///
    /// Wired to SizeChanged because the list grows and shrinks on every keystroke, and
    /// re-centring that often would make the whole palette jitter as you type. Only an
    /// actual overflow is worth moving for, and it costs the footer otherwise: the key list
    /// lives down there and it is the only documentation of the shortcuts.
    /// </summary>
    private void KeepOnScreen()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;

        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var rect))
            return;

        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;

        var y = rect.Bottom > area.Bottom ? area.Bottom - rect.Height : rect.Top;
        y = Math.Max(y, area.Top);

        if (y == rect.Top)
            return;

        Native.SetWindowPos(handle, IntPtr.Zero, rect.Left, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Centres the palette on the monitor holding <paramref name="reference"/>.
    ///
    /// Done in physical pixels through SetWindowPos rather than WPF's Left/Top, because on a
    /// mixed-DPI setup (laptop panel plus external monitor) WPF's device-independent units
    /// are relative to a different monitor's scaling and the window lands somewhere
    /// unexpected.
    /// </summary>
    public void CentreOn(IntPtr reference)
    {
        var screen = reference != IntPtr.Zero
            ? System.Windows.Forms.Screen.FromHandle(reference)
            : System.Windows.Forms.Screen.PrimaryScreen;

        var area = screen?.WorkingArea ?? System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;

        if (handle == IntPtr.Zero)
            return;

        // Sized from WPF's own measurement rather than the window rect. SizeToContent applies
        // a new height to the HWND a dispatcher cycle behind the layout pass, so asking the
        // window how tall it is right after filling the list answers with the old height, and
        // the palette spends that cycle at its new height in its old position: exactly the
        // "grows downward, then hops up" the move is supposed to be free of.
        var scale = Native.GetMonitorScale(reference);
        var width = (int)Math.Round(ActualWidth * scale);
        var height = (int)Math.Round(ActualHeight * scale);

        var x = area.Left + (area.Width - width) / 2;

        // Slightly above centre reads better than dead centre. Settled once, on the first
        // placement, and then held for the rest of the session: every later stage sizes its
        // list to fit below this line, so the palette grows and shrinks downward from a top
        // edge that never moves. A top derived from the current height instead would shift
        // on every stage change, and that shift lands a frame apart from the resize that
        // caused it, which is what reads as the palette settling before it slides.
        if (_anchorY < 0)
            _anchorY = area.Top + (int)Math.Max((area.Height - height) * 0.32, 0);

        Native.SetWindowPos(handle, IntPtr.Zero, x, _anchorY, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// <summary>Shows the palette and puts the caret in the search box.</summary>
    public void ShowPalette()
    {
        Show();

        // The constructor built the list before there was a window to measure against, so
        // the ceiling has to be applied now, and the list re-laid out under it.
        PrepareHeight();
        Reposition();

        Activate();
        Query.Focus();
        Keyboard.Focus(Query);
    }

    private static string Trim(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
