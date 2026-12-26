using KINORA.Server;

/// <summary>
/// Finds new, changed and deleted films live. It keeps listing the folders instead of waiting for system notifications,
/// because those do not arrive for files that another computer writes to a network share.
/// </summary>
sealed class LibraryWatcher(Database db, ScanCoordinator scans, IServiceProvider services, EventLogStore events, ILogger<LibraryWatcher> logger) : BackgroundService
{
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(10), RetryBroken = TimeSpan.FromHours(6);

    readonly Dictionary<string, string> _pending = new(StringComparer.Ordinal);                       // new files, until they stop growing
    readonly Dictionary<string, (string Stamp, DateTime At)> _tried = new(StringComparer.Ordinal);    // files that a scan could not add
    readonly HashSet<string> _missing = new(StringComparer.Ordinal), _offline = new(StringComparer.Ordinal);
    DateTime _due = DateTime.UtcNow.AddSeconds(20);

    public DateTimeOffset? LastCheck { get; private set; }

    /// <summary>Seconds between checks: 10 is "live", 0 turns them off.</summary>
    public async Task<int> IntervalAsync() => int.TryParse(await db.GetSettingAsync("auto_scan_seconds"), out var s) ? Limit(s) : 10;

    static int Limit(int seconds) => seconds <= 0 ? 0 : Math.Clamp(seconds, 10, 86400);

    public async Task SaveAsync(int seconds)
    {
        await db.SetSettingAsync("auto_scan_seconds", Limit(seconds).ToString());
        _due = DateTime.UtcNow;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stop);
                if (DateTime.UtcNow < _due) continue;
                var again = false;
                var seconds = 10;
                var started = DateTime.UtcNow;
                try
                {
                    seconds = await IntervalAsync();
                    if (seconds > 0) again = await CheckAsync();
                }
                catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Automatyczne sprawdzanie bibliotek nie powiodło się"); }
                // A file seen for the first time gets a second look soon, not after the whole interval.
                var wait = again ? Settle : TimeSpan.FromSeconds(Math.Max(seconds, 10));
                // A slow disk or a huge library rests ten times longer than one check takes.
                var rest = (DateTime.UtcNow - started) * 10;
                _due = DateTime.UtcNow + (rest > wait ? rest : wait);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>True when something still has to be confirmed by a second look.</summary>
    async Task<bool> CheckAsync()
    {
        var libraries = await db.GetLibrariesAsync();
        // Better rules for titles: files that still have no description are read once more after the update.
        if (await db.GetSettingAsync("title_rules") != "2")
        {
            var unmatched = await db.WithoutMatchAsync();
            foreach (var library in libraries)
                if (unmatched.Where(u => u.Library == library.Id && File.Exists(u.Path)).Select(u => u.Path).ToList() is { Count: > 0 } files)
                    scans.Start(library.Id, await db.GetPathsAsync(library.Id), library.Type, db, services.GetRequiredService<TmdbMetadata>(), events, new(files, null));
            await db.SetSettingAsync("title_rules", "2");
        }
        var known = await db.GetKnownMediaAsync();
        var hidden = await db.HiddenPathsAsync();
        var waiting = false;
        HashSet<string> pendingNow = new(StringComparer.Ordinal), missingNow = new(StringComparer.Ordinal);
        foreach (var library in libraries)
        {
            var roots = await db.GetPathsAsync(library.Id);
            if (roots.Count == 0) continue;
            if (scans.ActiveJobs.Any(j => j.LibraryId == library.Id)) { waiting = true; continue; }
            var mine = known.Where(k => k.Value.Library == library.Id).Select(k => k.Key).ToList();
            HashSet<string> present = new(StringComparer.Ordinal);
            List<string> ready = [];
            var complete = true;
            foreach (var root in roots)
            {
                var files = Directory.Exists(root) ? await Task.Run(() => ScanCoordinator.EnumerateVideos(root, () => complete = false).ToList()) : [];
                if (files.Count == 0 && ScanCoordinator.LooksOffline(root, mine))
                {
                    complete = false;
                    if (_offline.Add(root)) await events.WriteAsync("warning", "scanner", "Folder biblioteki jest niedostępny", $"{root}: brak plików, które były tu wcześniej. Biblioteka zostaje bez zmian. Sprawdź, czy dysk lub udział sieciowy jest podłączony.");
                    continue;
                }
                _offline.Remove(root);
                foreach (var file in files)
                {
                    if (hidden.Contains(file)) { _tried.Remove(file); continue; } // a restored file comes back at once
                    present.Add(file);
                    if (Stamp(file) is not { } stamp) continue;
                    if (known.TryGetValue(file, out var k) && k.Stamp == stamp) continue;
                    if (_tried.TryGetValue(file, out var t) && t.Stamp == stamp && DateTime.UtcNow - t.At < RetryBroken) continue;
                    // The same size and date twice in a row: the copying has finished.
                    if (_pending.TryGetValue(file, out var before) && before == stamp) { ready.Add(file); _tried[file] = (stamp, DateTime.UtcNow); }
                    else { _pending[file] = stamp; pendingNow.Add(file); waiting = true; }
                }
            }
            var gone = false;
            if (complete)
                foreach (var path in mine.Where(p => !present.Contains(p)))
                    if (_missing.Contains(path)) gone = true;
                    else { missingNow.Add(path); present.Add(path); waiting = true; }
            if (ready.Count == 0 && !gone) continue;
            scans.Start(library.Id, roots, library.Type, db, services.GetRequiredService<TmdbMetadata>(), events, new(ready, complete ? present : null));
        }
        foreach (var old in _pending.Keys.Where(p => !pendingNow.Contains(p)).ToList()) _pending.Remove(old);
        _missing.Clear();
        _missing.UnionWith(missingNow);
        LastCheck = DateTimeOffset.UtcNow;
        return waiting;
    }

    static string? Stamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists && f.Length > 0 ? Database.MediaStamp(f.Length, f.LastWriteTimeUtc.ToString("O")) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

/// <summary>A scan of selected files. Present: every file of the library, so that the others can be removed; null keeps them.</summary>
sealed record ScanSelection(List<string> Files, HashSet<string>? Present);
sealed record LibraryWatchSettings(int Seconds);
