using System.ComponentModel;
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
using Brushes = System.Windows.Media.Brushes;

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

        /// <summary>
        /// Sort this desktop: the windows on the current desktop as a queue, each with a
        /// suggested destination, Enter sending the highlighted (or marked) ones there.
        /// </summary>
        Sort,

        /// <summary>Choosing a destination for the windows picked in <see cref="Sort"/>.</summary>
        SortChooseTarget
    }

    private sealed class Row : INotifyPropertyChanged
    {
        public string Display { get; init; } = "";

        /// <summary>Secondary line used by window results.</summary>
        public string Detail { get; set; } = "";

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

        // ---- sort mode ----

        /// <summary>"→ Med", or "stays here", or empty when the record has nothing to say.</summary>
        public string Suggestion { get; init; } = "";

        /// <summary>The reason, in small type: "last seen there", "or Comm  ·  6 looked like this".</summary>
        public string SuggestionWhy { get; init; } = "";

        public bool SuggestionGuess { get; init; }

        /// <summary>The "stays here" case: drawn dim rather than blue.</summary>
        public bool SuggestionNone { get; init; }

        public bool HasSuggestion => Suggestion.Length > 0;

        /// <summary>Where Enter sends the window; null when there is no suggestion.</summary>
        public Guid? SuggestionTarget { get; init; }

        /// <summary>Show the tick/ring column at all (sort mode rows).</summary>
        public bool ShowMark { get; init; }

        public bool Marked { get; init; }

        /// <summary>Application identity, kept so the preview can ask a browser for its tabs.</summary>
        public WindowFaces.Face? Face { get; init; }

        /// <summary>Set when this row is a background Obsidian tab rather than the window
        /// itself: Enter focuses the window and then brings this tab to the front.</summary>
        public ObsidianTabs.NoteTab? Tab { get; init; }

        // ---- tile grid ----

        private ImageSource? _tile;

        /// <summary>The small picture in grid view, filled in as captures land.</summary>
        public ImageSource? Tile
        {
            get => _tile;
            set
            {
                _tile = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tile)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileIconVisibility)));
            }
        }

        public double TileWidth { get; init; } = 128;
        public double TileHeight { get; init; } = 80;
        public Visibility TileIconVisibility => Tile is null && Icon is not null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MarkVisibility => Marked ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// Replaces the detail line in place. Used when a browser's tab count arrives after
        /// the row is already on screen; rebuilding the whole list for that would lose the
        /// selection and flash.
        /// </summary>
        public void SetDetail(string detail)
        {
            Detail = detail;
            _detailSegments = Highlight.Plain(detail);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DetailSegments)));
        }
    }

    /// <summary>What the preview panel shows for a window: a picture and a word on where it came from.</summary>
    private sealed record Picture(ImageSource? Image, string Caption);

    /// <summary>One cell of the desktop mosaic.</summary>
    private sealed class MosaicCell : INotifyPropertyChanged
    {
        public IntPtr Handle { get; init; }

        private ImageSource? _image;

        /// <summary>Filled in as the capture lands; the app icon stands in until then.</summary>
        public ImageSource? Image
        {
            get => _image;
            set
            {
                _image = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconVisibility)));
            }
        }
        public ImageSource? Icon { get; init; }
        public string Title { get; init; } = "";
        public double CellHeight { get; init; }
        public Visibility IconVisibility => Image is null && Icon is not null ? Visibility.Visible : Visibility.Collapsed;

        private bool _selected;

        /// <summary>Highlighted by the right-arrow walk through the mosaic.</summary>
        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Outline)));
            }
        }

        public Brush Outline => _selected ? Brushes.DodgerBlue : Brushes.Transparent;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One line of the browser tab list.</summary>
    private sealed class TabLine
    {
        public string Title { get; init; } = "";
        public string Tag { get; init; } = "";
        public FontWeight Weight { get; init; } = FontWeights.Normal;
        public Brush Colour { get; init; } = Brushes.Gray;
        public Brush Dot { get; init; } = Brushes.Gray;
    }

    private readonly DesktopService _desktops;
    private readonly Config _config;
    private readonly AppState _state;
    private readonly Mode _mode;
    private readonly Action<string> _reportError;

    /// <summary>Roost's memory of windows, or null when RememberWindows is off.</summary>
    private readonly WindowLedger? _ledger;

    /// <summary>Sort mode: windows ticked for a batch move.</summary>
    private readonly HashSet<IntPtr> _marked = [];

    /// <summary>Sort mode: how many windows have left this desktop during this visit.</summary>
    private int _sent;

    /// <summary>Set while F4 has given another window the foreground; Deactivated is ignored.</summary>
    private bool _peeking;

    /// <summary>When ShowPalette ran; lets the Deactivated log say how long the palette lasted.</summary>
    private DateTime _shownAt = DateTime.UtcNow;

    /// <summary>Sort mode: windows asked to close. Hidden from the queue at once, since an
    /// app takes a moment to go and may first ask about unsaved work.</summary>
    private readonly HashSet<IntPtr> _closed = [];

    /// <summary>Windows waiting for a destination in the SortChooseTarget stage.</summary>
    private List<IntPtr> _pending = [];

    /// <summary>
    /// The desktop sort mode is working on: the one highlighted when F3 was pressed, else the
    /// one you are standing on. Sorting a desktop you are not on works the same way; its
    /// windows are cloaked rather than hidden, so their pictures still come.
    /// </summary>
    private Guid? _sortDesktop;

    /// <summary>
    /// Sort mode: what the search box says right now, resolved to a desktop. Typing in the
    /// queue names a destination, not a filter: arrow to a window, type a few letters, Enter.
    /// Null with text in the box means "create a desktop with this name".
    /// </summary>
    private Guid? _typedTarget;

    /// <summary>The sort queue as last drawn, so "the next window after this one" can be
    /// answered after the list has been rebuilt or replaced by the destination chooser.</summary>
    private List<Row> _sortRows = [];

    /// <summary>The window highlighted in the queue when a send began. The row after it is
    /// what should be highlighted when the queue comes back.</summary>
    private IntPtr _sortAnchor;

    /// <summary>Suggestions per window, computed once per list read.</summary>
    private readonly Dictionary<IntPtr, Suggestion?> _suggestions = [];

    /// <summary>Browser tab lists per window, for the life of the palette. Null means asked and
    /// got nothing; absent means not asked yet.</summary>
    private readonly Dictionary<IntPtr, IReadOnlyList<BrowserTabs.Tab>?> _tabs = [];
    private readonly HashSet<IntPtr> _tabsInFlight = [];

    /// <summary>Desktop mosaics per desktop, for the life of the palette.</summary>
    private readonly Dictionary<Guid, List<MosaicCell>> _mosaics = [];

    /// <summary>Which mosaic cell the right-arrow walk is on; -1 when the list has the arrows.</summary>
    private int _mosaicIndex = -1;

    /// <summary>Sort-mode panel widths, decided with the rest of the layout.</summary>
    private double _sortMainWidth, _sortPreviewWidth, _sortGridWidth;

    /// <summary>Width of one tile in the grid, chosen per queue so the whole pile fits.</summary>
    private double _tileWidth = 128;

    /// <summary>Grid pictures per window, so a rebuilt row gets its picture back at once.</summary>
    private readonly Dictionary<IntPtr, ImageSource?> _tiles = [];
    private bool _tilesRunning;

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

    private List<Row> _allDesktops = [];
    private Dictionary<Guid, List<IntPtr>> _windowsByDesktop = [];
    private Dictionary<Guid, int> _windowCounts = [];
    private Guid? _currentDesktop;
    private Guid? _capturedWindowDesktop;

    /// <summary>Application identity, colour and icon per window, cached for this palette.</summary>
    private readonly WindowFaces _faces = new();

    private readonly Dictionary<IntPtr, Picture> _previews = [];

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

    /// <summary>Obsidian tab lists per window, for search. Read on the UI thread because it
    /// is one small file, parsed once until Obsidian rewrites it; cached with the titles.</summary>
    private readonly Dictionary<IntPtr, IReadOnlyList<ObsidianTabs.NoteTab>?> _noteTabs = [];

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
        Action<string> reportError,
        WindowLedger? ledger = null,
        bool startInSort = false)
    {
        InitializeComponent();

        _desktops = desktops;
        _config = config;
        _state = state;
        _mode = mode;
        _captured = capturedWindow;
        _reportError = reportError;
        _ledger = ledger;

        // Decided once, before anything is measured: every panel's width comes from this and
        // the numbers must not move around underneath a palette that is already on screen.
        ChooseLayoutForMonitor();

        LoadDesktops();
        ShowMainStage(preserveQuery: false);

        if (startInSort)
            ShowSortStage();

        PreviewKeyDown += OnKey;

        SizeChanged += (_, _) => KeepOnScreen();

        // F4 hands the foreground to another window on purpose for a moment; that must not
        // read as the user clicking away.
        // Logged because a palette that opens and is gone before the user sees it leaves
        // nothing else behind (2026-12-20: every press closed it within moments, no error).
        Deactivated += (_, _) =>
        {
            var fg = Native.GetForegroundWindow();
            Log.Info($"palette deactivated after {(DateTime.UtcNow - _shownAt).TotalMilliseconds:F0} ms, " +
                     $"peeking={_peeking}, foreground now 0x{fg:X} \"{Native.GetWindowTitle(fg)}\"");
            if (!_peeking)
                Cancel();
        };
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
        _windowCounts = _windowsByDesktop.ToDictionary(kv => kv.Key, kv => kv.Value.Count);

        _currentDesktop = _desktops.GetCurrentDesktopId(_captured);

        // Anything derived from where windows live is stale the moment the list is re-read.
        _windowDesktops.Clear();
        _windowTitles.Clear();
        _noteTabs.Clear();
        _suggestions.Clear();

        RememberWindows();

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
        QueryEcho.Text = "";
        ApplyLayout();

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
        keys.Add("Delete  delete");
        keys.Add("F3  sort this desktop");
        keys.Add("F4  show it");
        keys.Add("→  into the desktop's pictures");
        keys.Add("type a new name  create");
        keys.Add("Esc  cancel");

        FooterText.Text = string.Join("      ", keys);
        UpdateHint();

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

        _rebuilding = true;
        Items.ItemsSource = rows;

        if (rows.Count > 0)
            Items.SelectedIndex = 0;

        _rebuilding = false;
        UpdatePreview();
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
        var selectedTab = (Items.SelectedItem as Row)?.Tab?.Title;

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

        _rebuilding = true;
        Items.ItemsSource = rows;

        if (rows.Count == 0)
        {
            Items.SelectedIndex = -1;
            _rebuilding = false;
            UpdatePreview();
            return;
        }

        // Typing more letters keeps a chosen window chosen while the ranking shifts around
        // it; only when it drops out entirely does the selection snap back to the best match.
        var keep = selectedHandle == IntPtr.Zero
            ? -1
            : rows.FindIndex(r => r.WindowHandle == selectedHandle && r.Tab?.Title == selectedTab);

        Items.SelectedIndex = keep >= 0 ? keep : 0;
        Items.ScrollIntoView(rows[Items.SelectedIndex]);
        _rebuilding = false;
        UpdatePreview();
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

            if (Matches(title, face.AppName, desktop.DisplayName, terms,
                    out var titleHits, out var appHits, out var score))
            {
                var detail = DetailFor(hWnd, face);

                rows.Add(new Row
                {
                    IsWindow = true,
                    WindowHandle = hWnd,
                    DesktopId = desktopId,
                    Display = title,
                    Detail = detail,
                    Accent = face.Accent,
                    Icon = face.Icon,
                    Face = face,
                    Badge = desktop.DisplayName,
                    IsHere = desktopId == current,
                    TitleSegments = Highlight.Split(title, titleHits),
                    DetailSegments = Highlight.Split(detail, appHits),
                    Index = zOrder,
                    Score = score
                });
            }

            if (terms.Length > 0 && ObsidianTabs.IsObsidian(face.ProcessName))
                rows.AddRange(BackgroundTabRows(hWnd, face, title, desktopId.Value, desktop.DisplayName,
                    desktopId == current, terms, zOrder));

            zOrder++;
        }

        return rows;
    }

    /// <summary>
    /// A row for each tab behind the front one in an Obsidian window that the query
    /// matches. The window title only names the front note, so without these a note open
    /// in a back tab cannot be found at all. The front tab is skipped: the window row is it.
    ///
    /// At least one term has to land in the tab's own title. Otherwise "obs" alone, or the
    /// name of the desktop, would list every tab of every Obsidian window.
    /// </summary>
    private IEnumerable<Row> BackgroundTabRows(
        IntPtr hWnd, WindowFaces.Face face, string frontTitle, Guid desktopId, string desktopName,
        bool isHere, string[] terms, int zOrder)
    {
        if (!_noteTabs.TryGetValue(hWnd, out var tabs))
            _noteTabs[hWnd] = tabs = ObsidianTabs.ReadNotes(hWnd);

        if (tabs is null)
            yield break;

        foreach (var tab in tabs)
        {
            if (tab.Front)
                continue;

            if (!terms.Any(t => tab.Title.Contains(t, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!Matches(tab.Title, face.AppName, desktopName, terms, out var titleHits, out var appHits, out var score))
                continue;

            var detail = $"{face.AppName}  ·  tab behind “{frontTitle}”";

            yield return new Row
            {
                IsWindow = true,
                WindowHandle = hWnd,
                DesktopId = desktopId,
                Display = tab.Title,
                Detail = detail,
                Accent = face.Accent,
                Icon = face.Icon,
                Face = face,
                Tab = tab,
                Badge = desktopName,
                IsHere = isHere,
                TitleSegments = Highlight.Split(tab.Title, titleHits),
                DetailSegments = Highlight.Split(detail, appHits),
                Index = zOrder,

                // Just under the same words on a front tab: a note already in view is the
                // likelier thing meant when the same title is open in two places.
                Score = score - 50
            };
        }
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

        // Sort mode gets the whole monitor: a thin queue on the left and the pile as pictures
        // across everything else, sized so the whole pile is on screen at once. The tiles are
        // the preview, so there is no separate one; the highlighted window's browser tabs go
        // under the grid instead. The destination chooser keeps a preview for its desktop rows.
        _sortMainWidth = Math.Max(340, Math.Min(460, available * 0.26));
        var rest = available - _sortMainWidth - PanelGap;
        _sortPreviewWidth = _config.ShowWindowPreview ? Math.Max(MinPreviewWidth, Math.Min(620, rest * 0.5)) : 0;
        _sortGridWidth = rest;

        ApplyLayout();
    }

    /// <summary>
    /// Sizes the panels for the current stage. Sort mode is wider than the rest; the switch
    /// is one resize in one layout pass, not an animation, and Reposition re-centres it in
    /// the same message.
    /// </summary>
    private void ApplyLayout()
    {
        var sorting = _stage is Stage.Sort or Stage.SortChooseTarget;

        // Sort mode is the same list-plus-preview as everywhere else unless the grid is
        // switched on in the config, in which case the grid takes the preview's place.
        var gridMode = _stage == Stage.Sort && _config.SortShowGrid;

        var main = gridMode ? _sortMainWidth : _mainWidth;
        var preview = gridMode ? 0 : _previewWidth;
        var grid = gridMode ? _sortGridWidth : 0;

        var gridShowing = grid > 0;
        var previewShowing = preview > 0;

        Banner.Width = main;
        MainPanel.Width = main;
        PreviewPanel.Width = Math.Max(1, preview);
        GridPanel.Width = Math.Max(1, grid);

        PreviewPanel.Visibility = previewShowing ? Visibility.Visible : Visibility.Collapsed;
        GridPanel.Visibility = gridShowing ? Visibility.Visible : Visibility.Collapsed;

        Width = ShadowRoom + main
                + (previewShowing ? PanelGap + preview : 0)
                + (gridShowing ? PanelGap + grid : 0);
    }

    private static readonly Duration FadeTime = new(TimeSpan.FromMilliseconds(170));

    /// <summary>Where the preview panel's fade is heading, which is not the same as where it
    /// is: two fades in one dispatcher frame (out, then straight back in) used to leave the
    /// panel invisible, because the second compared against an opacity the first had not
    /// yet changed and did nothing, and then the first finished.</summary>
    private double _fadeTarget = 0;

    private void Fade(UIElement element, double to)
    {
        if (Math.Abs(_fadeTarget - to) < 0.01)
            return;

        _fadeTarget = to;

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

    /// <summary>Set while a list is being refilled, so the preview is refreshed once at the
    /// end rather than on the clear-then-select pair every refill produces.</summary>
    private bool _rebuilding;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _mosaicIndex = -1;

        if (_rebuilding)
            return;

        if (Tiles.Visibility == Visibility.Visible && Items.SelectedItem is Row row
            && !ReferenceEquals(Tiles.SelectedItem, row))
        {
            Tiles.SelectedItem = row;
            Tiles.ScrollIntoView(row);
        }

        UpdatePreview();
    }

    /// <summary>
    /// Decides what the panel beside the list should show for the highlighted row, and
    /// shows it. A window row gets a picture of that window and, for a browser, its tabs.
    /// A desktop row with windows on it gets a mosaic of those windows. Anything else fades
    /// the panel out.
    ///
    /// Everything slow runs off the UI thread: PrintWindow is a synchronous message into
    /// another process, and the first UI Automation question to a browser can take most of
    /// a second. Results are cached for the life of the palette and carry the generation
    /// they were asked for, so a slow answer for a row you have already left is dropped.
    /// </summary>
    private void UpdatePreview()
    {
        var generation = ++_previewGeneration;

        UpdateHint();

        var row = Items.SelectedItem as Row;

        var window = _stage is Stage.Main or Stage.Sort && row is { IsWindow: true }
            ? row.WindowHandle
            : IntPtr.Zero;

        Guid? desktop = _stage switch
        {
            Stage.DeleteChooseTarget => _subject,
            Stage.Main or Stage.SortChooseTarget
                when row is { IsWindow: false, DesktopId: { } d } && CountOn(d) > 0 => d,
            _ => null
        };

        if (_stage == Stage.Sort && GridPanel.Visibility == Visibility.Visible)
        {
            UpdateGridTabs(row, generation);
            return;
        }

        var wanted = PreviewPanel.Visibility == Visibility.Visible
                     && (window != IntPtr.Zero || desktop is not null);

        PreviewPanel.IsHitTestVisible = wanted;
        Fade(PreviewPanel, wanted ? 1 : 0);

        if (!wanted)
            return;

        if (window != IntPtr.Zero)
            ShowWindowPreview(window, row!, generation);
        else
            ShowDesktopPreview(desktop!.Value, generation);
    }

    /// <summary>
    /// The greyed text in the search box in sort mode: the desktop a bare Enter would send
    /// the highlighted window to. Gone as soon as anything is typed.
    /// </summary>
    private void UpdateHint()
    {
        var hint = _stage == Stage.Sort && Query.Text.Length == 0
                   && Items.SelectedItem is Row { SuggestionTarget: { } target }
            ? NameOf(target)
            : "";

        QueryHint.Text = hint;
        QueryHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowWindowPreview(IntPtr hWnd, Row row, int generation)
    {
        Mosaic.Visibility = Visibility.Collapsed;
        PreviewNote.Visibility = Visibility.Collapsed;

        if (row.Tab is { NotePath: { } notePath } tab && ShowNotePreview(hWnd, tab, notePath, generation))
            return;

        var browser = _config.ShowBrowserTabs && row.Face is { } face && WindowTabs.Supports(face.ProcessName);
        var tabsKnown = _tabs.TryGetValue(hWnd, out var knownTabs) && knownTabs is { Count: > 0 };

        if (browser && tabsKnown)
            RenderTabs(knownTabs, generation);
        else
            TabsPanel.Visibility = Visibility.Collapsed;

        var haveTabs = !browser || tabsKnown;

        if (_previews.TryGetValue(hWnd, out var cached))
        {
            ShowPicture(cached, generation);

            // Picture known, tabs not (a minimized browser window the queue asked about
            // without restoring it). Fetch them now, restoring the window if that is what it
            // takes.
            if (!haveTabs && _tabsInFlight.Add(hWnd))
                FetchTabsRestoring(hWnd, row.Face!, generation);

            return;
        }

        // Enough pixels to fill the panel at 150% scaling without being upscaled and
        // blurred, and no more: this is held in memory for every row visited.
        var capture = Math.Max(480, (int)(PreviewPanel.Width * 1.6));
        var record = _ledger?.Of(hWnd);
        var minimized = Native.IsIconic(hWnd);
        var process = row.Face?.ProcessName ?? "";
        var fetchTabs = !haveTabs && _tabsInFlight.Add(hWnd);
        var onCurrent = (_windowDesktops.TryGetValue(hWnd, out var d) ? d : _desktops.GetWindowDesktopId(hWnd)) == _currentDesktop;

        // Two passes. The first is whatever can be had at once: a live frame, the stored
        // picture, or nothing, shown immediately so the panel never waits. The second only
        // runs when the first was weak (no picture, or a frame with a blank page) and does the
        // slow things: restore a minimized window without activating it; raise a covered one
        // on this desktop for a moment so an app that stopped painting (Obsidian behind other
        // windows) paints again; wait for a sleeping Chrome tab to reload. Whatever it gets
        // replaces the first pass on screen.
        Task.Run(() =>
        {
            var picture = TakePicture(hWnd, capture, record, minimized);
            var tabs = fetchTabs ? WindowTabs.Read(hWnd, process) : null;

            Dispatcher.BeginInvoke(() =>
            {
                _previews[hWnd] = picture;
                ShowPicture(picture, generation);

                if (fetchTabs && tabs is { Count: > 0 })
                {
                    _tabsInFlight.Remove(hWnd);
                    _tabs[hWnd] = tabs;
                    RefreshDetail(hWnd);
                    RenderTabs(tabs, generation);
                }
            });

            var weak = picture.Image is null || WindowPreview.HasBlankBody(picture.Image);
            var tabsWanted = fetchTabs && tabs is not { Count: > 0 };

            if ((weak || tabsWanted) && Native.IsWindow(hWnd))
            {
                ImageSource? better = null;

                if (minimized)
                {
                    if (weak || WindowTabs.NeedsWindowShowing(process))
                        WhileRestored(hWnd, putBack: true, () =>
                        {
                            if (weak)
                                better = CaptureWithRetries(hWnd, capture);

                            if (tabsWanted)
                                tabs = WindowTabs.Read(hWnd, process);
                        });
                }
                else if (weak && onCurrent)
                {
                    // Covered on this desktop. Raised behind the palette it is visible again,
                    // paints, and goes back where it was in the Z order.
                    var above = Native.GetWindowAbove(hWnd);
                    Native.BringToTopWithoutActivating(hWnd);
                    Thread.Sleep(300);
                    better = CaptureWithRetries(hWnd, capture, attempts: 5);
                    Native.PlaceBelowWithoutActivating(hWnd, above);
                }
                else if (weak)
                {
                    // Covered on another desktop: it will not paint while cloaked. One more
                    // look in case the first frame was simply early.
                    better = CaptureWithRetries(hWnd, capture, attempts: 2);
                }

                var improved = better is not null && !WindowPreview.HasBlankBody(better)
                               && (picture.Image is null || WindowPreview.HasBlankBody(picture.Image));

                if (improved)
                {
                    picture = new Picture(better, "Live  ·  fetched just now");

                    if (record is not null && PictureStore.Capture(hWnd, record))
                        _ledger?.MarkDirty();
                }

                Log.Info($"second look at 0x{hWnd:X}: picture={(improved ? "improved" : "unchanged")} tabs={tabs?.Count ?? 0}");

                Dispatcher.BeginInvoke(() =>
                {
                    if (improved)
                    {
                        _previews[hWnd] = picture;
                        ShowPicture(picture, generation);
                    }

                    if (tabsWanted)
                    {
                        _tabsInFlight.Remove(hWnd);
                        _tabs[hWnd] = tabs;
                        RefreshDetail(hWnd);
                        RenderTabs(tabs, generation);
                    }
                });
            }
            else if (fetchTabs && tabs is not { Count: > 0 })
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _tabsInFlight.Remove(hWnd);
                    _tabs[hWnd] = tabs;
                });
            }
        });
    }

    /// <summary>
    /// Grid mode (SortShowGrid): the highlighted window's tabs under the grid, and its tile
    /// picture if the grid pass could not get one. Both may need the window restored without
    /// activation for a moment; that happens once, on a worker.
    /// </summary>
    private void UpdateGridTabs(Row? row, int generation)
    {
        if (row is not { IsWindow: true })
        {
            GridTabs.Visibility = Visibility.Collapsed;
            return;
        }

        var hWnd = row.WindowHandle;
        var supported = _config.ShowBrowserTabs && row.Face is { } face && WindowTabs.Supports(face.ProcessName);
        var tabsKnown = _tabs.TryGetValue(hWnd, out var known) && known is { Count: > 0 };

        if (supported && tabsKnown)
            RenderTabs(known, generation);
        else
            GridTabs.Visibility = Visibility.Collapsed;

        var wantTabs = supported && !tabsKnown && !_tabsInFlight.Contains(hWnd);
        var wantPicture = row.Tile is null && _tiles.ContainsKey(hWnd) && Native.IsIconic(hWnd);

        if (!wantTabs && !wantPicture)
            return;

        if (wantTabs)
            _tabsInFlight.Add(hWnd);

        var process = row.Face?.ProcessName ?? "";
        var record = _ledger?.Of(hWnd);
        var width = (int)(_tileWidth * 2.2);

        Task.Run(() =>
        {
            IReadOnlyList<BrowserTabs.Tab>? tabs = wantTabs ? WindowTabs.Read(hWnd, process) : null;
            ImageSource? image = null;

            if (Native.IsWindow(hWnd)
                && (wantPicture || (wantTabs && tabs is not { Count: > 0 } && WindowTabs.NeedsWindowShowing(process))))
            {
                WhileRestored(hWnd, putBack: true, () =>
                {
                    if (wantPicture && CaptureWithRetries(hWnd, width) is { } got)
                    {
                        image = got;
                        if (record is not null && PictureStore.Capture(hWnd, record))
                            _ledger?.MarkDirty();
                    }

                    if (wantTabs && tabs is not { Count: > 0 })
                        tabs = WindowTabs.Read(hWnd, process);
                });
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (wantTabs)
                {
                    _tabsInFlight.Remove(hWnd);
                    _tabs[hWnd] = tabs;
                    RefreshDetail(hWnd);
                    RenderTabs(tabs, generation);
                }

                if (image is not null)
                {
                    _tiles[hWnd] = image;
                    if (Items.ItemsSource is IEnumerable<Row> rows)
                        foreach (var r in rows)
                            if (r.WindowHandle == hWnd)
                                r.Tile = image;
                }
            });
        });
    }

    /// <summary>Tabs for a browser window whose picture is already known: restore it if it is
    /// minimized and will not answer otherwise.</summary>
    private void FetchTabsRestoring(IntPtr hWnd, WindowFaces.Face face, int generation)
    {
        Task.Run(() =>
        {
            var tabs = WindowTabs.Read(hWnd, face.ProcessName);

            if (tabs is not { Count: > 0 } && Native.IsIconic(hWnd) && WindowTabs.NeedsWindowShowing(face.ProcessName))
                WhileRestored(hWnd, putBack: true, () => tabs = WindowTabs.Read(hWnd, face.ProcessName));

            Dispatcher.BeginInvoke(() =>
            {
                _tabsInFlight.Remove(hWnd);
                _tabs[hWnd] = tabs;
                RefreshDetail(hWnd);
                RenderTabs(tabs, generation);
            });
        });
    }

    /// <summary>
    /// Runs <paramref name="work"/> with a minimized window restored but not activated, and
    /// minimizes it again afterwards when asked. Not activating is what keeps this invisible
    /// on another desktop and focus-neutral on this one. Worker thread only.
    /// </summary>
    private static void WhileRestored(IntPtr hWnd, bool putBack, Action work)
    {
        var wasMinimized = Native.IsIconic(hWnd);

        if (wasMinimized)
        {
            Native.RestoreWithoutActivating(hWnd);
            Thread.Sleep(250); // a frame or two to draw itself
        }

        try
        {
            work();
        }
        finally
        {
            if (wasMinimized && putBack)
                Native.MinimizeWithoutActivating(hWnd);
        }
    }

    /// <summary>
    /// A window that has been asleep needs a moment to draw, and a Chrome tab that was put to
    /// sleep needs a couple of seconds to reload: the frame comes first and the page follows.
    /// Ask a few times, and take a frame with a blank body only when nothing better arrived.
    /// </summary>
    private static ImageSource? CaptureWithRetries(IntPtr hWnd, int width, int attempts = 6)
    {
        ImageSource? frameOnly = null;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (WindowPreview.Capture(hWnd, width) is { } image)
            {
                if (!WindowPreview.HasBlankBody(image))
                    return image;

                frameOnly = image;
            }

            Thread.Sleep(attempt < 2 ? 300 : 500);
        }

        return frameOnly;
    }

    /// <summary>
    /// F4's picture: the window restored (and, on another desktop, put back), photographed
    /// with retries, and the stored picture refreshed. Worker thread only.
    /// </summary>
    private Picture FetchPicture(IntPtr hWnd, int width, WindowRecord? record, bool restoreMinimized)
    {
        var wasMinimized = Native.IsIconic(hWnd);
        ImageSource? image = null;

        WhileRestored(hWnd, putBack: restoreMinimized, () => image = CaptureWithRetries(hWnd, width));

        if (image is null)
        {
            Log.Info($"could not get a picture of 0x{hWnd:X} even after restoring it");
            return new Picture(null, "No preview available: the app would not draw itself.");
        }

        if (record is not null)
        {
            PictureStore.Capture(hWnd, record);
            _ledger?.MarkDirty();
        }

        return new Picture(image, wasMinimized ? "Live  ·  fetched just now" : "Live");
    }

    /// <summary>
    /// Live capture first; the stored picture second; an explanation third. Windows has no
    /// picture of a minimized window and will not give one to anyone, so for those the
    /// stored picture is the only picture there is, and the caption says how old it is.
    /// </summary>
    private static Picture TakePicture(IntPtr hWnd, int width, WindowRecord? record, bool minimized)
    {
        if (!minimized && WindowPreview.Capture(hWnd, width) is { } live)
            return new Picture(live, "Live");

        if (record is not null && PictureStore.Load(record) is { } stored)
            return new Picture(stored,
                (minimized ? "Minimized  ·  " : "") + $"picture from {Ago(record.Pictured)}");

        return new Picture(null, minimized
            ? "Minimized, and Roost has never seen it open.\nF4 shows it for a moment and takes its picture."
            : "No picture yet. Chrome and Obsidian stop drawing a window that is covered.\nF4 shows it for a moment and takes its picture; opening it yourself does the same.");
    }

    private static string Ago(DateTime? utc)
    {
        if (utc is null)
            return "earlier";

        var span = DateTime.UtcNow - utc.Value;

        return span.TotalMinutes < 2 ? "just now"
            : span.TotalMinutes < 90 ? $"{(int)span.TotalMinutes} min ago"
            : span.TotalHours < 36 ? $"{(int)Math.Round(span.TotalHours)} h ago"
            : $"{(int)Math.Round(span.TotalDays)} days ago";
    }

    /// <summary>
    /// The preview for a back Obsidian tab: the note's own text where the picture would be.
    /// A picture of the window shows the tab in front, which reads as the wrong result
    /// (Bill, 2026-11-08). False when the note could not be read, and the picture is shown
    /// after all.
    /// </summary>
    private bool ShowNotePreview(IntPtr hWnd, ObsidianTabs.NoteTab tab, string notePath, int generation)
    {
        var lines = ObsidianTabs.ReadNoteStart(notePath, 60);
        if (lines is null)
            return false;

        var text = (Brush)FindResource("TextBrush");

        PreviewNote.Inlines.Clear();
        PreviewNote.Inlines.Add(new System.Windows.Documents.Run(tab.Title) { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = text });

        foreach (var line in lines)
        {
            PreviewNote.Inlines.Add(new System.Windows.Documents.LineBreak());
            PreviewNote.Inlines.Add(new System.Windows.Documents.Run(line.Text)
            {
                FontWeight = line.Heading ? FontWeights.SemiBold : FontWeights.Normal,
                FontSize = line.Heading ? 13 : 12
            });
        }

        // The panel grows to its content, so a long note is cut at roughly the height a
        // picture of the window would take, not at the bottom of the screen.
        PreviewNote.MaxHeight = Math.Max(200, PreviewPanel.Width * 0.75);
        PreviewNote.Visibility = Visibility.Visible;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewEmpty.Visibility = Visibility.Collapsed;

        PreviewCaption.Text = "The note Enter opens. The window is showing another tab right now.";
        PreviewCaption.Visibility = Visibility.Visible;

        var tabs = ObsidianTabs.Read(hWnd);
        if (_config.ShowBrowserTabs && tabs is { Count: > 0 })
            RenderTabs(tabs, generation);
        else
            TabsPanel.Visibility = Visibility.Collapsed;

        return true;
    }

    private void ShowPicture(Picture picture, int generation)
    {
        if (generation != _previewGeneration || _closing)
            return;

        var hasImage = picture.Image is not null;

        PreviewNote.Visibility = Visibility.Collapsed;
        PreviewImage.Source = picture.Image;
        PreviewImage.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;

        PreviewEmpty.Text = hasImage ? "" : picture.Caption;
        PreviewEmpty.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;

        PreviewCaption.Text = picture.Caption;
        PreviewCaption.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Reads a browser's tabs off the UI thread, once, and calls back on it.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<(IntPtr Handle, WindowFaces.Face Face)> _tabQueue = new();
    private bool _tabWorkerRunning;

    /// <summary>
    /// Queues a window for its tab count. One worker drains the queue in the order rows were
    /// listed, so the top of the list fills in first and each row updates as its answer lands.
    /// Forty windows asked at once used to contend for the browser and all arrive together at
    /// the end; one at a time, the first is on screen in under a second.
    /// </summary>
    private void FetchTabs(IntPtr hWnd, WindowFaces.Face face)
    {
        if (_tabs.ContainsKey(hWnd) || !_tabsInFlight.Add(hWnd))
            return;

        _tabQueue.Enqueue((hWnd, face));
        StartTabWorker();
    }

    private void StartTabWorker()
    {
        if (_tabWorkerRunning || _tabQueue.IsEmpty)
            return;

        _tabWorkerRunning = true;

        Task.Run(() =>
        {
            while (!_closing && _tabQueue.TryDequeue(out var job))
            {
                var tabs = WindowTabs.Read(job.Handle, job.Face.ProcessName);

                Dispatcher.BeginInvoke(() =>
                {
                    _tabsInFlight.Remove(job.Handle);
                    _tabs[job.Handle] = tabs;
                    RefreshDetail(job.Handle);

                    if (Items.SelectedItem is Row r && r.WindowHandle == job.Handle && tabs is { Count: > 0 })
                        RenderTabs(tabs, _previewGeneration);
                });
            }

            // Anything queued between the last dequeue and here gets a fresh worker.
            Dispatcher.BeginInvoke(() =>
            {
                _tabWorkerRunning = false;
                StartTabWorker();
            });
        });
    }

    private void RenderTabs(IReadOnlyList<BrowserTabs.Tab>? tabs, int generation)
    {
        if (generation != _previewGeneration || _closing)
            return;

        if (tabs is null || tabs.Count == 0)
        {
            TabsPanel.Visibility = Visibility.Collapsed;
            GridTabs.Visibility = Visibility.Collapsed;
            return;
        }

        var text = (Brush)FindResource("TextBrush");
        var dim = (Brush)FindResource("DimBrush");
        var accent = (Brush)FindResource("AccentBrush");

        // Under the grid: one wrapped line, the front tab bold, so it costs the grid as
        // little height as possible.
        GridTabsText.Inlines.Clear();
        GridTabsText.Inlines.Add(new System.Windows.Documents.Run($"{tabs.Count} tab{(tabs.Count == 1 ? "" : "s")}:  ") { Foreground = dim });
        for (var i = 0; i < tabs.Count; i++)
        {
            if (i > 0)
                GridTabsText.Inlines.Add(new System.Windows.Documents.Run("   ·   ") { Foreground = dim });

            GridTabsText.Inlines.Add(new System.Windows.Documents.Run(tabs[i].Title)
            {
                Foreground = tabs[i].Active ? text : dim,
                FontWeight = tabs[i].Active ? FontWeights.SemiBold : FontWeights.Normal
            });
        }
        GridTabs.Visibility = _stage == Stage.Sort ? Visibility.Visible : Visibility.Collapsed;

        // On a back-tab search result the picture still shows the front tab, because that is
        // what the window looks like until Enter switches it. Saying which tab Enter opens is
        // what keeps the picture from reading as the wrong result.
        var opening = (Items.SelectedItem as Row)?.Tab?.Title;

        // Said in the header too: the list is cut off at the panel's bottom edge, and a tab
        // far down an 11-tab strip is marked below the fold where nobody sees it.
        TabsHeader.Text = (tabs.Count == 1 ? "1 tab" : $"{tabs.Count} tabs")
            + (opening is not null ? $"  ·  Enter opens “{opening}”" : "");
        Tabs.ItemsSource = tabs.Select(t =>
        {
            var opens = opening is not null && t.Title == opening;
            return new TabLine
            {
                Title = t.Title,
                Tag = opens ? "Enter opens this" : t.Active ? "in front" : "",
                Weight = t.Active || opens ? FontWeights.SemiBold : FontWeights.Normal,
                Colour = t.Active || opens ? text : dim,
                Dot = opens || (opening is null && t.Active) ? accent : dim
            };
        }).ToList();

        TabsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>"Google Chrome  ·  7 tabs" once the count is known, plain app name until then.</summary>
    private string DetailFor(IntPtr hWnd, WindowFaces.Face face) =>
        _tabs.TryGetValue(hWnd, out var tabs) && tabs is { Count: > 0 }
            ? $"{face.AppName}  ·  {(tabs.Count == 1 ? "1 tab" : $"{tabs.Count} tabs")}"
            : face.AppName;

    /// <summary>Updates the on-screen row for a window whose tab count has just arrived.</summary>
    private void RefreshDetail(IntPtr hWnd)
    {
        if (Items.ItemsSource is not IEnumerable<Row> rows)
            return;

        foreach (var row in rows)
        {
            // A background-tab row says which window it is in, not how many tabs that has.
            if (row.IsWindow && row.WindowHandle == hWnd && row.Tab is null && row.Face is { } face)
                row.SetDetail(DetailFor(hWnd, face));
        }
    }

    /// <summary>
    /// A peek at a desktop: small pictures of up to six of its windows, so "what is on Med"
    /// can be answered without going there. Windows on other desktops are cloaked, not
    /// hidden, so PrintWindow still draws them; minimized ones fall back to the stored
    /// picture, then to the app's icon.
    /// </summary>
    private void ShowDesktopPreview(Guid desktopId, int generation)
    {
        PreviewNote.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewEmpty.Visibility = Visibility.Collapsed;
        TabsPanel.Visibility = Visibility.Collapsed;

        if (_mosaics.TryGetValue(desktopId, out var cached))
        {
            RenderMosaic(desktopId, cached, generation);
            return;
        }

        const int most = 8;

        var handles = _windowsByDesktop.TryGetValue(desktopId, out var all) ? all.Take(most).ToList() : [];

        if (handles.Count == 0)
        {
            RenderMosaic(desktopId, [], generation);
            return;
        }

        // Cells are half the panel wide; the height keeps a 16:10 window from being cropped
        // and gives a portrait one letterbox room, without the mosaic outgrowing the list.
        var cellWidth = (_previewWidth - 24 - 16) / 2;
        var cellHeight = Math.Round(cellWidth * 0.62);
        var captureWidth = (int)(cellWidth * 1.6);

        // Identity and titles are read here, on the UI thread, where the caches live. The cells
        // go on screen at once with the app's icon standing in, and the pictures land one by
        // one from the top: a mosaic that appears all at once appears late.
        var jobs = handles.Select(h =>
        {
            var face = _faces.Of(h);
            var title = _windowTitles.TryGetValue(h, out var t)
                ? t
                : _windowTitles[h] = WindowFaces.CleanTitle(Native.GetWindowTitle(h), face);
            var cell = new MosaicCell { Handle = h, Icon = face.Icon, Title = title, CellHeight = cellHeight };
            return (Cell: cell, Record: _ledger?.Of(h), Minimized: Native.IsIconic(h));
        }).ToList();

        var cells = jobs.Select(j => j.Cell).ToList();
        _mosaics[desktopId] = cells;
        RenderMosaic(desktopId, cells, generation);

        var elsewhere = desktopId != _currentDesktop;

        Task.Run(() =>
        {
            foreach (var job in jobs)
            {
                if (_closing)
                    break;

                var image = TakePicture(job.Cell.Handle, captureWidth, job.Record, job.Minimized).Image;

                // Minimized, never photographed, and on another desktop: restoring it there is
                // invisible, so fetch one. On this desktop the same would flash eight windows.
                if (image is null && job.Minimized && elsewhere && Native.IsWindow(job.Cell.Handle))
                {
                    WhileRestored(job.Cell.Handle, putBack: true, () =>
                    {
                        image = CaptureWithRetries(job.Cell.Handle, captureWidth, attempts: 3);
                        if (image is not null && job.Record is not null && PictureStore.Capture(job.Cell.Handle, job.Record))
                            _ledger?.MarkDirty();
                    });
                }

                if (image is not null)
                    Dispatcher.BeginInvoke(() => job.Cell.Image = image);
            }
        });
    }

    /// <summary>Moves the mosaic highlight; below zero hands the arrows back to the list.</summary>
    private void SelectMosaic(List<MosaicCell> cells, int index)
    {
        for (var i = 0; i < cells.Count; i++)
            cells[i].Selected = i == index;

        _mosaicIndex = index < 0 ? -1 : index;

        if (_mosaicIndex >= 0)
            PreviewCaption.Text = $"{cells[_mosaicIndex].Title}  ·  Enter to go to it";
        else if (Items.SelectedItem is Row { DesktopId: { } d })
            PreviewCaption.Text = MosaicCaption(d, cells.Count);
    }

    private string MosaicCaption(Guid desktopId, int shown)
    {
        var count = CountOn(desktopId);
        return $"On {NameOf(desktopId)}  ·  {count} window{(count == 1 ? "" : "s")}"
               + (count > shown ? $"  ·  showing {shown}" : "")
               + (shown > 0 ? "  ·  → to pick one" : "");
    }

    private void RenderMosaic(Guid desktopId, List<MosaicCell> cells, int generation)
    {
        if (generation != _previewGeneration || _closing)
            return;

        foreach (var cell in cells)
            cell.Selected = false;
        _mosaicIndex = -1;

        Mosaic.ItemsSource = cells;
        Mosaic.Visibility = cells.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        PreviewCaption.Text = MosaicCaption(desktopId, cells.Count);
        PreviewCaption.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// F4: bring the highlighted window up so it can be looked at, and take its picture.
    ///
    /// On the current desktop the window is restored (if minimized) and raised without
    /// being activated, so it appears directly behind the palette while the search box
    /// keeps the typing focus: press F4, glance, type the desktop, Enter. It stays open
    /// afterwards, which is what the Win+Tab habit this replaces did too. On another
    /// desktop nothing is visible either way, so a minimized window is restored, captured
    /// and minimized again in one go.
    /// </summary>
    private void ShowIt(IntPtr hWnd)
    {
        if (!Native.IsWindow(hWnd) || _peeking)
            return;

        var onCurrent = _desktops.GetWindowDesktopId(hWnd) == _currentDesktop;
        var minimized = Native.IsIconic(hWnd);

        Log.Info($"F4 on 0x{hWnd:X} \"{Native.GetWindowTitle(hWnd)}\" minimized={minimized} onCurrent={onCurrent}");

        var record = _ledger?.Of(hWnd);
        var capture = Math.Max(480, (int)(PreviewPanel.Width * 1.6));
        var generation = _previewGeneration;

        if (onCurrent)
        {
            // Real focus, for real. A window an app has stopped drawing (Obsidian and Chrome
            // do this once covered for a while) does not start again when merely raised or
            // restored without activation; measured 2026-09-09, it starts a second or two
            // after it is actually activated. So F4 gives it the foreground, waits, takes the
            // picture, and takes the foreground back. The palette stays open through it
            // because Deactivated is ignored while peeking.
            _peeking = true;

            if (minimized)
                Native.RestoreWithoutActivating(hWnd);

            Native.SetForegroundWindow(hWnd);

            var palette = new System.Windows.Interop.WindowInteropHelper(this).Handle;

            Task.Run(() =>
            {
                Thread.Sleep(1500);
                var image = CaptureWithRetries(hWnd, capture, attempts: 5);

                if (image is not null && record is not null && PictureStore.Capture(hWnd, record))
                    _ledger?.MarkDirty();

                _ = Dispatcher.BeginInvoke(() =>
                {
                    var back = Native.ForceForeground(palette);
                    Activate();
                    Query.Focus();
                    Keyboard.Focus(Query);
                    _peeking = false;

                    Log.Info($"F4 peek of 0x{hWnd:X}: picture={(image is not null)} foreground back={back}");

                    var picture = image is not null
                        ? new Picture(image, "Live  ·  fetched just now")
                        : new Picture(null, "Still no picture: the app did not draw even with focus.");

                    _previews[hWnd] = picture;

                    if (Items.SelectedItem is Row r && r.WindowHandle == hWnd)
                        ShowPicture(picture, _previewGeneration);
                });
            });

            return;
        }

        Task.Run(() =>
        {
            // On another desktop nothing is visible, so restore, photograph, put back.
            var picture = FetchPicture(hWnd, capture, record, restoreMinimized: !onCurrent);

            _ = Dispatcher.BeginInvoke(() =>
            {
                _previews[hWnd] = picture;

                if (generation == _previewGeneration && Items.SelectedItem is Row r && r.WindowHandle == hWnd)
                    ShowPicture(picture, generation);
            });
        });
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

            case Stage.Sort:
                UpdateTypedTarget();
                ApplySortFilter(Query.Text);
                break;

            case Stage.SortChooseTarget:
                ApplySortTargetFilter(Query.Text);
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
        else if (_stage == Stage.SortChooseTarget)
        {
            CommitSortTarget(follow: false);
        }
        else if (_stage == Stage.Sort)
        {
            // A click in sort mode only highlights: the preview updates and the keys act on
            // it. Sending on a click would make a mis-click a move.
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

            // Inside the desktop mosaic, Esc steps back to the list rather than closing.
            if (_mosaicIndex >= 0 && _stage == Stage.Main && Mosaic.ItemsSource is List<MosaicCell> cells)
            {
                SelectMosaic(cells, -1);
                return;
            }

            switch (_stage)
            {
                case Stage.Main:
                    Cancel();
                    break;

                case Stage.Sort:
                    _marked.Clear(); // a mark left behind must not act on a later visit
                    ShowMainStage(preserveQuery: false);
                    break;

                case Stage.SortChooseTarget:
                    _pending = [];
                    ShowSortStage(preserveQuery: false, select: _sortAnchor);
                    break;

                default:
                    ShowMainStage(preserveQuery: false, select: _subject);
                    break;
            }

            return;
        }

        // Inside the desktop mosaic (entered with →), the arrows walk its two columns and
        // Esc or ← past the first cell hand them back to the list.
        if (_mosaicIndex >= 0 && _stage == Stage.Main && Mosaic.ItemsSource is List<MosaicCell> walk
            && key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Escape && !ctrl)
        {
            e.Handled = true;

            var next = key switch
            {
                Key.Up => _mosaicIndex - 2,
                Key.Down => _mosaicIndex + 2,
                Key.Left => _mosaicIndex - 1,
                Key.Right => _mosaicIndex + 1,
                _ => -1
            };

            if (next >= walk.Count)
                next = _mosaicIndex; // nothing below or to the right

            SelectMosaic(walk, next < 0 && key != Key.Left && key != Key.Escape ? _mosaicIndex : next);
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

            case Stage.Sort:
                OnSortKey(e, key, ctrl, alt);
                break;

            case Stage.SortChooseTarget:
                if (key == Key.Enter)
                {
                    e.Handled = true;
                    CommitSortTarget(follow: alt);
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
            // A window picked out of the mosaic: go to it, the way Enter on its own row would.
            case Key.Enter when !ctrl && !alt && _mosaicIndex >= 0
                                && Mosaic.ItemsSource is List<MosaicCell> chosen
                                && _mosaicIndex < chosen.Count:
                e.Handled = true;
                OpenWindow(chosen[_mosaicIndex].Handle);
                break;

            case Key.Enter:
                e.Handled = true;
                Confirm(alt ? ConfirmAction.MoveAndFollow : ctrl ? ConfirmAction.MoveAndStay : ConfirmAction.Go);
                break;

            case Key.F2 when desktop?.DesktopId is { } toRename:
                e.Handled = true;
                ShowRenameStage(toRename);
                break;

            // F3 sorts the highlighted desktop when you have actually picked one (typed a name
            // or arrowed to a row). Straight after opening, the top row is the desktop you
            // came FROM, not the one you are on, and sorting that would be a surprise: the
            // first end-to-end run sorted "HQ AI VPs" when the tester was standing on Comm.
            case Key.F3:
                e.Handled = true;
                var picked = Query.Text.Trim().Length > 0 || Items.SelectedIndex > 0;
                var chosenDesktop = picked ? desktop?.DesktopId ?? _currentDesktop : _currentDesktop;
                if (chosenDesktop != _sortDesktop)
                    _marked.Clear(); // marks belong to one queue
                _sortDesktop = chosenDesktop;
                ShowSortStage();
                break;

            // Right walks into the mosaic beside a desktop row; left walks back out. The
            // search box keeps the arrows while there is text for the caret to move through.
            case Key.Right when desktop is not null && Mosaic.Visibility == Visibility.Visible
                                && Mosaic.ItemsSource is List<MosaicCell> { Count: > 0 } cells
                                && (Query.Text.Length == 0 || Query.CaretIndex == Query.Text.Length):
                e.Handled = true;
                SelectMosaic(cells, Math.Min(_mosaicIndex + 1, cells.Count - 1));
                break;



            case Key.F4 when Items.SelectedItem is Row { IsWindow: true } shown:
                e.Handled = true;
                ShowIt(shown.WindowHandle);
                break;

            // Bare Delete, not Alt+Delete, which means it collides with forward-delete in
            // the search box. QueryTakesDelete settles that: the box wins only when there is
            // actually something to its right to delete, which is the one case where the
            // keystroke would have done anything there. Type a filter and the caret sits at
            // the end, so Delete does what the footer says.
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

        // Step over informational rows so the selection never lands somewhere inert, and
        // so a separator in the middle of the list is not a wall the arrow keys stop at.
        var step = delta < 0 ? -1 : 1;
        var next = Math.Clamp(Items.SelectedIndex + delta, 0, count - 1);

        while (next >= 0 && next < count && Items.Items[next] is Row { Selectable: false })
            next += step;

        if (next < 0 || next >= count)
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
        if (Items.SelectedItem is Row { IsWindow: true } row)
            OpenWindow(row.WindowHandle, row.Tab);
    }

    /// <summary>Switches to a window's desktop and focuses it, then closes. With a background
    /// Obsidian tab, that tab is brought to the front once the window has focus.</summary>
    private void OpenWindow(IntPtr hWnd, ObsidianTabs.NoteTab? tab = null)
    {
        if (_closing)
            return;

        // The live filter normally removes closed windows. Check once more before hiding
        // so a close between the last keystroke and Enter can be repaired in place.
        if (!Native.IsWindow(hWnd) || Native.GetWindowTitle(hWnd).Length == 0)
        {
            _reportError("That window closed while it was selected.");
            ApplyFilter(Query.Text);
            return;
        }

        _closing = true;
        Hide();

        try
        {
            if (_desktops.FocusWindow(hWnd, out var target, out var error))
            {
                RecordDeparture(target);

                if (tab is not null)
                    Task.Run(() =>
                    {
                        try
                        {
                            ObsidianTabs.SwitchTo(hWnd, tab);
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"could not switch Obsidian to \"{tab.Title}\": {ex.Message}");
                        }
                    });
            }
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

        // Hand focus back to where the user was, so cancelling is a true no-op. Unless the
        // captured window has since been sent to another desktop (sort mode does that, and so
        // does a move-and-stay): activating a window that lives elsewhere makes Windows switch
        // to it, so Esc would drag the view to wherever the last window went. The end-to-end
        // test caught this. Anchor the foreground on this desktop instead, as StayPut does.
        var capturedHere = _captured != IntPtr.Zero && Native.IsWindow(_captured)
                           && _desktops.GetWindowDesktopId(_captured) == _currentDesktop;

        if (capturedHere)
            Native.SetForegroundWindow(_captured);
        else if (_currentDesktop is { } here)
            _desktops.HoldForegroundOn(here, exclude: _captured);

        Close();
    }

    // -----------------------------------------------------------------------
    // remembering
    // -----------------------------------------------------------------------

    /// <summary>
    /// Brings the window record up to date with everything currently open. Runs on every
    /// list read, which is the one place the palette already knows every window's desktop,
    /// so it costs a title read and a rect per window on top of work already being done.
    /// </summary>
    private void RememberWindows()
    {
        if (_ledger is null)
            return;

        foreach (var (desktopId, handles) in _windowsByDesktop)
        {
            foreach (var hWnd in handles)
            {
                Native.GetWindowThreadProcessId(hWnd, out var processId);
                if (processId == (uint)Environment.ProcessId)
                    continue;

                var face = _faces.Of(hWnd);

                if (!_windowTitles.TryGetValue(hWnd, out var title))
                    _windowTitles[hWnd] = title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);

                _ledger.Touch(hWnd, desktopId, face, title);
            }
        }

        _ledger.Flush();
    }

    private Suggestion? SuggestionFor(IntPtr hWnd, Guid current, ISet<Guid> existing)
    {
        if (_ledger is null)
            return null;

        if (!_suggestions.TryGetValue(hWnd, out var suggestion))
            _suggestions[hWnd] = suggestion = _ledger.Suggest(hWnd, current, existing, NameOf);

        return suggestion;
    }

    // -----------------------------------------------------------------------
    // sort this desktop
    // -----------------------------------------------------------------------

    /// <summary>
    /// The queue view: every window on the desktop you are standing on, each with where it
    /// probably belongs. Enter sends the highlighted one there and the next lights up, so a
    /// pile of sixty windows after a restart is a run of Enters with a glance at each. The
    /// palette stays open throughout.
    /// </summary>
    private void ShowSortStage(bool preserveQuery = false, IntPtr select = default)
    {
        _stage = Stage.Sort;
        _sortDesktop ??= _currentDesktop;

        Query.Visibility = Visibility.Visible;
        ApplyLayout();

        if (!preserveQuery)
        {
            _suppressFilter = true;
            Query.Text = "";
            _suppressFilter = false;
        }

        HeaderText.Text = SortHeader();

        FooterText.Text = string.Join("      ",
            "type  filter, or name a desktop and Enter sends there",
            "Enter  send to the suggestion",
            "Ctrl+Enter  pick from a list",
            "↓  leave it here, next",
            "F4  show it",
            "Ctrl+Space  mark",
            "Ctrl+A  mark all shown",
            "Delete  close it",
            "Esc  back");

        UpdateTypedTarget();

        PrepareHeight();
        ApplySortFilter(Query.Text, select);
        Reposition();

        Query.Focus();
        Keyboard.Focus(Query);
    }

    private string SortHeader()
    {
        if (_sortDesktop is not { } current)
            return "Sort this desktop";

        var remaining = CountOn(current);
        var total = remaining + _sent;

        var text = $"Sort {NameOf(current)}  ·  {remaining} of {total} window{(total == 1 ? "" : "s")} still there";

        if (_sent > 0)
            text += $"  ·  {_sent} sent";

        if (_marked.Count > 0)
            text += $"  ·  {_marked.Count} marked";

        return text;
    }

    /// <summary>
    /// Fills the queue. Windows with a plain suggestion first, then guesses, then the ones
    /// the record has nothing to say about, each group in Z order, so the top of the list is
    /// where Enter is most likely to be right. A typed filter narrows the queue the same way
    /// the main list narrows.
    /// </summary>
    private void ApplySortFilter(string query, IntPtr select = default)
    {
        // Typing in sort mode does two things at once: it narrows the queue to the windows
        // that match (title, app), and if it also names a desktop, Enter sends there (see
        // UpdateTypedTarget). "obsidian" shows the Obsidian windows and offers the Obsidian
        // desktop, which is usually the whole job. When no window matches the text, the queue
        // is left whole so the highlighted window can still be sent to the named desktop.
        query = query.Trim();
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Which window to leave highlighted: the one asked for (the row after a sent one),
        // else the one already highlighted, else the top.
        var keepHandle = select != IntPtr.Zero
            ? select
            : (Items.SelectedItem as Row)?.WindowHandle ?? IntPtr.Zero;

        var rows = new List<Row>();

        if (_sortDesktop is { } current)
        {
            var desktops = _desktops.List();
            var existing = desktops.Select(d => d.Id).ToHashSet();
            var here = NameOf(current);
            var handles = _windowsByDesktop.TryGetValue(current, out var list) ? list : [];
            var z = 0;

            SizeTiles(handles.Count);

            foreach (var hWnd in handles)
            {
                Native.GetWindowThreadProcessId(hWnd, out var processId);
                if (processId == (uint)Environment.ProcessId || _closed.Contains(hWnd))
                    continue;

                var face = _faces.Of(hWnd);

                if (!_windowTitles.TryGetValue(hWnd, out var title))
                    _windowTitles[hWnd] = title = WindowFaces.CleanTitle(Native.GetWindowTitle(hWnd), face);

                if (!Matches(title, face.AppName, here, terms, out var titleHits, out var appHits, out var score))
                    continue;

                var suggestion = SuggestionFor(hWnd, current, existing);
                var livedHere = suggestion is null && _ledger?.HasLivedOn(hWnd, current) == true;
                var detail = DetailFor(hWnd, face);

                rows.Add(new Row
                {
                    IsWindow = true,
                    WindowHandle = hWnd,
                    DesktopId = current,
                    Display = title,
                    Detail = detail,
                    Accent = face.Accent,
                    Icon = face.Icon,
                    Face = face,
                    TitleSegments = Highlight.Split(title, titleHits),
                    DetailSegments = Highlight.Split(detail, appHits),
                    Index = z++,
                    Score = score,
                    ShowMark = true,
                    Marked = _marked.Contains(hWnd),
                    Suggestion = suggestion is not null
                        ? $"→ {NameOf(suggestion.Desktop)}{(suggestion.Guess ? "?" : "")}"
                        : livedHere ? "stays here" : "",
                    SuggestionWhy = suggestion?.Why ?? (livedHere ? "always here" : ""),
                    SuggestionGuess = suggestion?.Guess ?? false,
                    SuggestionNone = suggestion is null && livedHere,
                    SuggestionTarget = suggestion?.Desktop,
                    TileWidth = _tileWidth,
                    TileHeight = Math.Round(_tileWidth * 0.62),
                    Tile = _tiles.TryGetValue(hWnd, out var tile) ? tile : null
                });
            }

            if (rows.Count == 0 && terms.Length > 0 && _typedTarget is not null)
            {
                // Nothing matched as a window; the text is a destination. Show the whole queue.
                ApplySortFilter("", select);
                return;
            }

            static int Group(Row r) => r.SuggestionTarget is null ? 2 : r.SuggestionGuess ? 1 : 0;

            rows = rows
                .OrderBy(Group)
                .ThenByDescending(r => terms.Length > 0 ? r.Score : 0)
                .ThenBy(r => r.Index)
                .ToList();

            // A line between "has a suggestion" and "does not", when both are present, so
            // the run of Enters has a visible end.
            var firstPlain = rows.FindIndex(r => r.SuggestionTarget is null);
            if (firstPlain > 0)
                rows.Insert(firstPlain, new Row { Selectable = false, Display = "— no suggestion —" });
        }

        _rebuilding = true;
        Items.ItemsSource = rows;
        _sortRows = rows;

        // The grid shows the same rows minus the separator, and follows the list's selection.
        Tiles.ItemsSource = rows.Where(r => r.Selectable).ToList();

        if (rows.Count == 0)
        {
            Items.SelectedIndex = -1;
            _rebuilding = false;
            UpdatePreview();
            return;
        }

        var index = keepHandle != IntPtr.Zero ? rows.FindIndex(r => r.WindowHandle == keepHandle) : -1;

        if (index < 0)
            index = 0;

        while (index < rows.Count && !rows[index].Selectable)
            index++;

        if (index >= rows.Count)
            index = rows.FindIndex(r => r.Selectable);

        Items.SelectedIndex = index;

        if (index >= 0)
        {
            Items.ScrollIntoView(rows[index]);
            Tiles.SelectedItem = rows[index];
            Tiles.ScrollIntoView(rows[index]);
        }

        _rebuilding = false;
        UpdatePreview();

        if (GridPanel.Visibility == Visibility.Visible)
            StartTiles(rows);

        // Tab counts for the browser windows in the queue, filled in as they arrive. Only
        // here: this is the view where "which of these six BlueSphereAI windows" matters most.
        if (_config.ShowBrowserTabs)
        {
            foreach (var row in rows)
            {
                if (row.Face is { } face && WindowTabs.Supports(face.ProcessName))
                    FetchTabs(row.WindowHandle, face);
            }
        }

        UpdateHint();
    }

    /// <summary>
    /// Resolves the typed text to a desktop (best fuzzy match, the current one excluded) and
    /// says so at the right of the box, so Enter never sends somewhere unannounced.
    /// </summary>
    private void UpdateTypedTarget()
    {
        var query = Query.Text.Trim();
        _typedTarget = null;

        if (query.Length == 0)
        {
            QueryEcho.Text = "";
            UpdateHint();
            return;
        }

        var best = _desktops.List()
            .Where(d => d.Id != _sortDesktop)
            .Select(d => (d, score: FuzzyScore(d.DisplayName, query)))
            .Where(x => x.score >= 0)
            .OrderByDescending(x => x.score)
            .FirstOrDefault();

        _typedTarget = best.d?.Id;

        QueryEcho.Text = best.d is not null ? $"Enter  →  {best.d.DisplayName}" : "";

        UpdateHint();
    }

    private void OnSortKey(KeyEventArgs e, Key key, bool ctrl, bool alt)
    {
        var row = Items.SelectedItem as Row;

        switch (key)
        {
            case Key.Enter when ctrl:
                e.Handled = true;
                if (Chosen(row) is { Count: > 0 } toPlace)
                    ShowSortTargetStage(toPlace);
                break;

            // Something typed: that is the destination, for the highlighted window or the
            // marked ones. The box clears afterwards so the next Enter is a considered one.
            case Key.Enter when Query.Text.Trim().Length > 0 && _typedTarget is not null:
                e.Handled = true;
                SendTyped(row);
                break;

            case Key.Enter:
                e.Handled = true;
                SendChosen(row);
                break;

            // Space is the search box's word separator, so marking is Ctrl+Space, or a bare
            // Space when the box is empty and Space would have typed nothing useful.
            case Key.Space when ctrl || Query.Text.Length == 0:
                e.Handled = true;
                if (row is { IsWindow: true })
                    ToggleMark(row.WindowHandle);
                break;

            case Key.A when ctrl:
                e.Handled = true;
                MarkAllShown();
                break;

            case Key.F4 when row is { IsWindow: true }:
                e.Handled = true;
                ShowIt(row.WindowHandle);
                break;

            // Close the highlighted window (or the marked ones). Closing came out of the
            // main list on 2026-08-29 because Windows already offers it three ways there; in
            // the sort queue it is the other half of triage, next to "send it somewhere".
            // Same forward-delete rule as the main list for sharing the key with the box.
            case Key.Delete when !QueryTakesDelete():
                e.Handled = true;
                CloseChosen(row);
                break;

        }
    }

    /// <summary>
    /// Picks a tile size so that <paramref name="count"/> tiles fit in the grid panel at once,
    /// which is the point of the grid: the whole pile in view. Widest tiles that fit, from
    /// three across on a laptop to as many as it takes on a 4K panel; never narrower than a
    /// title is readable at.
    /// </summary>
    private void SizeTiles(int count)
    {
        const double perTileChrome = 18;   // ListBoxItem padding and margin, both sides
        const double textLines = 48;       // title, app, suggestion beneath the picture
        const double minTile = 110;

        var width = Math.Max(GridPanel.Width - 12, 200);
        var ceiling = Tiles.MaxHeight > 0 && !double.IsInfinity(Tiles.MaxHeight) ? Tiles.MaxHeight : Items.MaxHeight;
        var height = Math.Max(ceiling, 300);

        _tileWidth = minTile;

        for (var columns = 3; columns <= 12; columns++)
        {
            var tile = Math.Floor(width / columns) - perTileChrome;
            if (tile < minTile)
                break;

            var rows = Math.Ceiling(Math.Max(count, 1) / (double)columns);
            var needed = rows * (Math.Round(tile * 0.62) + textLines + perTileChrome);

            _tileWidth = tile;

            if (needed <= height)
                break;
        }
    }

    private void OnTileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Tiles.SelectedItem is Row row && !ReferenceEquals(Items.SelectedItem, row))
            Items.SelectedItem = row;
    }

    /// <summary>
    /// Takes the grid's pictures, one window at a time on one worker, in list order, and
    /// hands each to its row as it lands. Sequential on purpose: sixty PrintWindows at once
    /// would stall every app on the desktop for a moment, and the first rows are the ones
    /// being looked at.
    /// </summary>
    private void StartTiles(List<Row> rows)
    {
        if (_tilesRunning)
            return;

        var wanted = rows
            .Where(r => r.IsWindow && !_tiles.ContainsKey(r.WindowHandle))
            .Select(r => (r.WindowHandle, Record: _ledger?.Of(r.WindowHandle), Minimized: Native.IsIconic(r.WindowHandle)))
            .ToList();

        if (wanted.Count == 0)
            return;

        _tilesRunning = true;
        var width = (int)(_tileWidth * 2.2);

        Task.Run(() =>
        {
            foreach (var (hWnd, record, minimized) in wanted)
            {
                if (_closing)
                    break;

                var image = TakePicture(hWnd, width, record, minimized).Image;

                Dispatcher.BeginInvoke(() =>
                {
                    _tiles[hWnd] = image;

                    if (Items.ItemsSource is IEnumerable<Row> current)
                        foreach (var row in current)
                            if (row.WindowHandle == hWnd)
                                row.Tile = image;
                });
            }

            Dispatcher.BeginInvoke(() =>
            {
                _tilesRunning = false;

                // Rows that arrived while this pass ran (a filter change, a send) get theirs now.
                if (GridPanel.Visibility == Visibility.Visible && _stage == Stage.Sort
                    && Items.ItemsSource is List<Row> latest)
                    StartTiles(latest);
            });
        });
    }

    /// <summary>
    /// Asks the chosen windows to close and drops them from the queue. The app decides: one
    /// with unsaved work will put up its own prompt, which is why the request is posted and
    /// the palette does not wait for the window to go.
    /// </summary>
    private void CloseChosen(Row? row)
    {
        // Closing is the one irreversible thing here, so it never reaches past what is in
        // front of you: the marked set only when the highlighted window is one of them, else
        // just the highlighted window. Marks you forgot about cannot close anything.
        var windows = row is { IsWindow: true } && _marked.Contains(row.WindowHandle)
            ? Chosen(row)
            : row is { IsWindow: true } ? [row.WindowHandle] : [];

        if (windows.Count == 0)
            return;

        var next = NextInQueue(row?.WindowHandle ?? IntPtr.Zero, windows);

        foreach (var hWnd in windows)
        {
            Log.Info($"closing \"{Native.GetWindowTitle(hWnd)}\" from the sort queue");
            Native.CloseWindow(hWnd);
            _closed.Add(hWnd);
            _marked.Remove(hWnd);
        }

        HeaderText.Text = SortHeader();
        ApplySortFilter(Query.Text, next);
    }

    /// <summary>Enter with a destination typed: send there, creating the desktop if need be.</summary>
    private void SendTyped(Row? row)
    {
        var windows = Chosen(row);
        if (windows.Count == 0)
            return;

        if (_typedTarget is not { } target)
            return;

        MoveMany(windows, target, row?.WindowHandle ?? IntPtr.Zero, keepQuery: false);
    }

    /// <summary>The windows an action applies to: the marked ones if any, else the highlighted one.</summary>
    private List<IntPtr> Chosen(Row? row)
    {
        if (_marked.Count > 0)
            return _marked.Where(Native.IsWindow).ToList();

        return row is { IsWindow: true } ? [row.WindowHandle] : [];
    }

    /// <summary>
    /// Enter in sort mode. One window: to its suggestion, or ask where if it has none. Several
    /// marked: to their shared suggestion if they all agree, otherwise ask once for the lot.
    /// </summary>
    private void SendChosen(Row? row)
    {
        var windows = Chosen(row);
        if (windows.Count == 0)
            return;

        if (_sortDesktop is not { } current)
            return;

        var existing = _desktops.List().Select(d => d.Id).ToHashSet();

        var targets = windows
            .Select(h => SuggestionFor(h, current, existing)?.Desktop)
            .Distinct()
            .ToList();

        var anchor = row?.WindowHandle ?? IntPtr.Zero;

        if (targets.Count == 1 && targets[0] is { } agreed)
            MoveMany(windows, agreed, anchor);
        else
            ShowSortTargetStage(windows);
    }

    private void ToggleMark(IntPtr hWnd)
    {
        if (!_marked.Remove(hWnd))
            _marked.Add(hWnd);

        HeaderText.Text = SortHeader();
        ApplySortFilter(Query.Text);
    }

    /// <summary>Marks every window currently listed, or clears them all if they already are.</summary>
    private void MarkAllShown()
    {
        if (Items.ItemsSource is not IEnumerable<Row> rows)
            return;

        var shown = rows.Where(r => r.IsWindow).Select(r => r.WindowHandle).ToList();

        if (shown.Count > 0 && shown.All(_marked.Contains))
            _marked.ExceptWith(shown);
        else
            _marked.UnionWith(shown);

        HeaderText.Text = SortHeader();
        ApplySortFilter(Query.Text);
    }

    /// <summary>
    /// The window to highlight once <paramref name="leaving"/> have gone: the first one after
    /// <paramref name="anchor"/> in the queue that is staying, else the nearest one before it.
    /// Answered from the queue as it was drawn, by identity rather than by index, so it holds
    /// whether one window goes or five marked ones scattered through the list do, and whether
    /// the queue is still on screen or the destination chooser has replaced it.
    /// </summary>
    private IntPtr NextInQueue(IntPtr anchor, ICollection<IntPtr> leaving)
    {
        var handles = _sortRows.Where(r => r.IsWindow).Select(r => r.WindowHandle).ToList();
        var at = handles.IndexOf(anchor);

        if (at < 0)
            return IntPtr.Zero;

        for (var i = at + 1; i < handles.Count; i++)
            if (!leaving.Contains(handles[i]))
                return handles[i];

        for (var i = at - 1; i >= 0; i--)
            if (!leaving.Contains(handles[i]))
                return handles[i];

        return IntPtr.Zero;
    }

    /// <summary>
    /// Moves windows off this desktop with the palette still up and still holding the
    /// foreground, so nothing switches. Then re-reads and redraws the queue with the
    /// selection on the row that slid into the sent one's place.
    /// </summary>
    private void MoveMany(List<IntPtr> windows, Guid target, IntPtr anchor, bool keepQuery = false)
    {
        var next = NextInQueue(anchor, windows);

        MoveManyCore(windows, target);

        LoadDesktops();
        ShowSortStage(preserveQuery: keepQuery, select: next);
    }

    private int MoveManyCore(List<IntPtr> windows, Guid target)
    {
        var moved = 0;

        foreach (var hWnd in windows)
        {
            if (!Native.IsWindow(hWnd))
                continue;

            if (_desktops.MoveWindow(hWnd, target, follow: false, out var error))
            {
                moved++;
                _marked.Remove(hWnd);

                if (_ledger?.Of(hWnd) is { } record)
                    record.Desktop = target;
            }
            else
            {
                _reportError(error ?? "Could not move the window.");
            }
        }

        if (moved > 0)
        {
            _sent += moved;
            _state.RecordDestination(target, _config.RecentDestinationCount);
            _ledger?.MarkDirty();
        }

        return moved;
    }

    /// <summary>
    /// Where should these go? The desktops in positional order, filterable, with a create
    /// row for a name that matches nothing, exactly like the delete stage's question.
    /// </summary>
    private void ShowSortTargetStage(List<IntPtr> windows)
    {
        _stage = Stage.SortChooseTarget;
        _pending = windows;
        _sortAnchor = (Items.SelectedItem as Row)?.WindowHandle ?? IntPtr.Zero;
        QueryEcho.Text = "";
        ApplyLayout();

        HeaderText.Text = windows.Count == 1
            ? $"Send  “{Trim(_windowTitles.TryGetValue(windows[0], out var t) ? t : Native.GetWindowTitle(windows[0]), 60)}”  to:"
            : $"Send {windows.Count} windows to:";

        FooterText.Text = string.Join("      ",
            "Enter  send there and stay",
            "Alt+Enter  send and follow",
            "type a new name  create",
            "Esc  back");

        Query.Visibility = Visibility.Visible;

        _suppressFilter = true;
        Query.Text = "";
        _suppressFilter = false;

        ApplySortTargetFilter("");

        Query.Focus();
        Keyboard.Focus(Query);
    }

    private void ApplySortTargetFilter(string query)
    {
        query = query.Trim();

        var rows = new List<Row>();

        foreach (var d in _desktops.List())
        {
            if (d.Id == _sortDesktop)
                continue;

            if (query.Length > 0 && FuzzyScore(d.DisplayName, query) < 0)
                continue;

            rows.Add(new Row
            {
                DesktopId = d.Id,
                Index = d.Index,
                Display = $"{d.Index + 1}.  {d.DisplayName}",
                Count = CountOn(d.Id).ToString(),
                Badge = d.Id == _state.PreviousDesktop ? "previous" : ""
            });
        }

        if (query.Length > 0)
        {
            rows = rows.OrderByDescending(r => FuzzyScore(NameFromDisplay(r.Display), query)).ToList();

            var exact = _desktops.List().Any(d =>
                string.Equals(d.DisplayName, query, StringComparison.OrdinalIgnoreCase));

            if (!exact)
                rows.Add(new Row
                {
                    NewName = query,
                    Index = int.MaxValue,
                    Display = $"Create desktop  “{query}”",
                    Badge = _config.InsertNewDesktopAfterCurrent ? "new  ·  after current" : "new"
                });
        }

        _rebuilding = true;
        Items.ItemsSource = rows;
        Items.SelectedIndex = rows.Count > 0 ? 0 : -1;

        if (rows.Count > 0)
            Items.ScrollIntoView(rows[0]);

        _rebuilding = false;
        UpdatePreview();
    }

    private void CommitSortTarget(bool follow)
    {
        if (_closing || Items.SelectedItem is not Row row)
            return;

        Guid target;

        if (row.NewName is { } name)
        {
            if (!_desktops.CreateDesktop(name, _config.InsertNewDesktopAfterCurrent, out var created, out var error))
            {
                _reportError(error ?? "Could not create the desktop.");
                return;
            }

            _state.RecordCreated(created);
            _state.SnapshotNames(_desktops.List());
            target = created;
        }
        else if (row.DesktopId is { } chosen)
        {
            target = chosen;
        }
        else
        {
            return;
        }

        var windows = _pending;
        _pending = [];

        if (follow)
        {
            MoveManyCore(windows, target);
            SwitchAndClose(target);
            return;
        }

        MoveMany(windows, target, _sortAnchor);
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

        // The grid stands beside the list and must not outgrow it. Its own chrome is the
        // panel margin around the ListBox.
        Tiles.MaxHeight = Math.Max(120, listChrome + Items.MaxHeight - 12);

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

        _shownAt = DateTime.UtcNow;
        var activated = Activate();
        Query.Focus();
        Keyboard.Focus(Query);

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var fg = Native.GetForegroundWindow();
        Log.Info($"palette shown: visible={IsVisible}, at {Left:F0},{Top:F0} {ActualWidth:F0}x{ActualHeight:F0}, " +
                 $"activated={activated}, foreground is palette={fg == handle} (0x{fg:X})");
    }

    private static string Trim(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
