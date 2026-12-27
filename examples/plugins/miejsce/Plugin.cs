// Plugin Kinory: ostrzeżenie, gdy na dysku kończy się miejsce.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Globalization;
using System.Text.Json;

[Plugin("Mało miejsca na dysku", "1.0", Author = "gekomod", Description = "Ostrzega w Dzienniku, gdy na dysku z filmami lub danymi serwera zostaje mało miejsca.")]
[Setting("limit", "Ostrzegaj poniżej (GB)", Kind = SettingKind.Number, Default = "50", Help = "Sprawdza co 10 minut dyski z filmami, także sieciowe, oraz dysk z danymi serwera.")]
public class DiskSpacePlugin : KinoraPlugin
{
    const double GB = 1024d * 1024 * 1024;
    sealed record Disk(string Place, long Total, long Free);

    double _limit;
    /// <summary>A network disk that is gone can hold a check forever. Such a place is not asked again until it answers.</summary>
    readonly Dictionary<string, Task<Disk?>> _waiting = [];
    string StateFile => Path.Combine(Kinora.DataFolder, "ostrzezenia.json");

    public override TimeSpan? Every => TimeSpan.FromMinutes(10);

    public override async Task StartAsync(CancellationToken stop)
    {
        if (!double.TryParse(Kinora.Setting("limit"), NumberStyles.Float, CultureInfo.InvariantCulture, out _limit) || !(_limit > 0)) throw new Exception("Próg musi być liczbą większą od zera.");
        // The server gives a start 30 seconds, and the list of films may take a while.
        try { await CheckAsync(stop).WaitAsync(TimeSpan.FromSeconds(20), stop); } catch (TimeoutException) { /* the timer tries again */ }
    }

    public override Task OnTimerAsync(CancellationToken stop) => CheckAsync(stop);

    async Task CheckAsync(CancellationToken stop)
    {
        var folders = (await Kinora.GetMediaAsync()).Select(m => Path.GetDirectoryName(m.Path)).OfType<string>().Append(Kinora.DataFolder).Distinct().ToList();
        var mounts = DriveInfo.GetDrives().Select(d => d.Name).OrderByDescending(n => n.Length).ToList();
        var places = folders.Select(f => mounts.FirstOrDefault(m => Inside(f, m))).OfType<string>().Distinct().ToList();
        var answers = await Task.WhenAll(places.Select(p => ReadAsync(p, stop)));
        var warned = Load();
        // Several folders of one disk give the same numbers, so they are one warning.
        foreach (var disk in answers.OfType<Disk>().GroupBy(d => (d.Total, d.Free / (100 * 1024 * 1024))))
        {
            var names = disk.Select(d => d.Place).Order(StringComparer.Ordinal).ToList();
            var free = disk.Min(d => d.Free) / GB;
            if (free < _limit)
            {
                if (!names.Any(warned.Contains)) await Kinora.LogAsync("Kończy się miejsce na dysku", $"{string.Join(", ", names)}: zostało {Size(free)} z {Size(disk.Key.Total / GB)}.", warning: true);
                warned.UnionWith(names);
            }
            // A little above the limit is not enough, otherwise one disk could warn over and over.
            else if (free > _limit * 1.05) warned.ExceptWith(names);
        }
        await File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(warned), stop);
    }

    async Task<Disk?> ReadAsync(string place, CancellationToken stop)
    {
        Task<Disk?> reading;
        lock (_waiting)
        {
            if (_waiting.TryGetValue(place, out var old) && !old.IsCompleted) return null;
            _waiting[place] = reading = Task.Factory.StartNew(() =>
            {
                try { var d = new DriveInfo(place); return d.TotalSize > 0 ? new Disk(place, d.TotalSize, d.AvailableFreeSpace) : null; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            }, default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        try { return await reading.WaitAsync(TimeSpan.FromSeconds(10), stop); } catch (TimeoutException) { return null; }
    }

    static bool Inside(string folder, string mount)
    {
        var how = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return folder.Equals(mount, how) || folder.StartsWith(Path.EndsInDirectorySeparator(mount) ? mount : mount + Path.DirectorySeparatorChar, how);
    }

    static string Size(double gb) => gb >= 1024 ? $"{(gb / 1024).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')} TB" : $"{gb.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')} GB";
    HashSet<string> Load() { try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(StateFile)) ?? []; } catch (Exception e) when (e is IOException or JsonException) { return []; } }
}
