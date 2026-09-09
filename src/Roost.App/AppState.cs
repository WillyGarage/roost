using System.IO;
using System.Text.Json;

namespace Roost.App;

/// <summary>
/// Small persisted state: recently used destinations, the last desktop we created, and
/// a GUID-to-name snapshot.
///
/// The name snapshot exists because Explorer crashes and major Windows updates can drop
/// desktop names. Keeping our own copy means they can be restored instead of retyped.
/// </summary>
public sealed class AppState
{
    /// <summary>Destination desktop GUIDs, most recently used first.</summary>
    public List<Guid> RecentDestinations { get; set; } = [];

    /// <summary>
    /// The desktop we most recently left, which the palette puts on the top row so
    /// "hotkey, Enter" is a straight toggle back, the way Alt+Tab returns to the last
    /// window.
    ///
    /// Deliberately not just RecentDestinations[0]: that list also remembers where windows
    /// were sent, and sending a window somewhere you did not go should not change what
    /// "go back" means.
    /// </summary>
    public Guid? PreviousDesktop { get; set; }

    /// <summary>Target for the send-to-last-created hotkey.</summary>
    public Guid? LastCreatedDesktop { get; set; }

    /// <summary>GUID to name, as last seen. Backup only; the registry is the source of truth.</summary>
    public Dictionary<string, string> KnownNames { get; set; } = [];

    /// <summary>
    /// The boot for which the after-restart notice has already been shown, so it is shown
    /// once per restart and not on every Roost start.
    /// </summary>
    public DateTime? NoticedBoot { get; set; }

    private static string FilePath { get; } = Path.Combine(Config.Directory, "state.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath), Options)
                       ?? new AppState();
        }
        catch (Exception ex)
        {
            Log.Error("state.json could not be read, starting fresh", ex);
        }

        return new AppState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Config.Directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception ex)
        {
            Log.Error("could not save state", ex);
        }
    }

    /// <summary>Moves a destination to the front of the recent list.</summary>
    public void RecordDestination(Guid desktopId, int keep)
    {
        RecentDestinations.Remove(desktopId);
        RecentDestinations.Insert(0, desktopId);

        if (RecentDestinations.Count > Math.Max(keep, 0))
            RecentDestinations.RemoveRange(keep, RecentDestinations.Count - keep);

        Save();
    }

    /// <summary>
    /// Records the desktop just left: the go-back target, and a recent destination too,
    /// since somewhere you went is somewhere you may want to send a window.
    /// </summary>
    public void RecordDeparture(Guid desktopId, int keep)
    {
        PreviousDesktop = desktopId;
        RecordDestination(desktopId, keep); // saves
    }

    public void RecordCreated(Guid desktopId)
    {
        LastCreatedDesktop = desktopId;
        Save();
    }

    /// <summary>Refreshes the name backup from whatever the registry currently reports.</summary>
    public void SnapshotNames(IEnumerable<Roost.Interop.VirtualDesktopInfo> desktops)
    {
        var changed = false;

        foreach (var d in desktops.Where(d => !d.IsUnnamed))
        {
            var key = d.Id.ToString();
            if (!KnownNames.TryGetValue(key, out var existing) || existing != d.Name)
            {
                KnownNames[key] = d.Name!;
                changed = true;
            }
        }

        if (changed)
            Save();
    }
}
