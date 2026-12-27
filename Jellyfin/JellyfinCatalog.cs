using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace KINORA.Server;

/// <summary>Uneven: MPEG-4 video whose frames have no proper times (null: not checked yet). Some TVs stutter on it without reporting an error.</summary>
public sealed record ProbeStream(int Index, string Type, string? Codec, string? Language, string? Title, int? Width, int? Height,
    string? Range, int? BitDepth, int? Channels, string? Layout, string? Profile, bool Default, bool Forced, bool? Uneven = null);
/// <summary>Container is what the file really is (mkv, avi, mp4…), whatever its name says; "" when it cannot be read, null when read by a version that did not record it.</summary>
public sealed record ProbeData(double Duration, List<ProbeStream> Streams, string? Container = null);
public sealed record SeasonEpisode(int Number, string? Name, string? Overview, string? Still, int? Runtime);
public sealed record UserState(bool Favorite, bool Played, long PositionTicks, string? LastPlayed);

/// <summary>One movie, series, season or episode as the apps see it.</summary>
public sealed class Entry
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public required string Name { get; set; }
    public required MediaRow Row { get; init; }
    /// <summary>Stable key of the user state (favourite, watched, position).</summary>
    public required string StateKey { get; init; }
    public string Sort { get; set; } = "";
    public Entry? Series { get; init; }
    public Entry? Season { get; init; }
    public int? SeasonNumber { get; init; }
    public int? Number { get; init; }
    public string? Overview { get; set; }
    public string? Still { get; set; }
    /// <summary>Title logo of a film or a series.</summary>
    public string? Logo { get; set; }
    public long? Ticks { get; set; }
    public DateTime Added { get; set; }
    public ProbeData? Probe { get; set; }
    public List<Entry> Seasons { get; } = [];
    public List<Entry> Episodes { get; } = [];
    public string[] Genres => Split(Row.Genres);
    public string[] Cast => Split(Row.Cast);
    static string[] Split(string? s) => (s ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record MediaRow(long Id, long LibraryId, string Path, string Title, int? Year, string? Overview, string? Poster, string? Backdrop, int? TmdbId,
    double? Rating, string? Duration, string? Genres, string? Cast, string? SeriesTitle, int? Season, int? Episode, string? EpisodeName, bool Special, long Size, DateTime Modified, string? ImdbId = null);
public sealed record LibraryRow(long Id, string Name, string Type, string? Cover);

public sealed class Snapshot
{
    public List<LibraryRow> Libraries { get; } = [];
    public List<Entry> Movies { get; } = [];
    public List<Entry> Series { get; } = [];
    public Dictionary<string, Entry> ById { get; } = [];
    /// <summary>The same catalogue with only these libraries.</summary>
    public Snapshot Only(HashSet<long> libraries)
    {
        var part = new Snapshot();
        part.Libraries.AddRange(Libraries.Where(l => libraries.Contains(l.Id)));
        part.Movies.AddRange(Movies.Where(e => libraries.Contains(e.Row.LibraryId)));
        part.Series.AddRange(Series.Where(e => libraries.Contains(e.Row.LibraryId)));
        foreach (var (id, e) in ById) if (libraries.Contains(e.Row.LibraryId)) part.ById[id] = e;
        return part;
    }
    public LibraryRow? Library(string? id) => id == null ? null : Libraries.FirstOrDefault(l => Ids.Library(l.Id) == id);
}

/// <summary>Jellyfin identifiers are 32 hex digits; ours carry a fixed prefix, the kind and a number.</summary>
public static class Ids
{
    static string Make(int kind, ulong value) => $"4b494e4f5241{kind:x4}{value:x16}";
    static ulong Hash(string key) => BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public static string Library(long id) => Make(1, (ulong)id);
    public static string Media(long id) => Make(2, (ulong)id);
    public static string Series(string key) => Make(3, Hash(key));
    public static string Season(string key, int number) => Make(4, Hash(key + "|" + number));
    public static string Person(string name) => Make(5, Hash(name.ToLowerInvariant()));
    public static string User(long id) => Make(6, (ulong)id);
    public static string Tag(string url) => Hash(url).ToString("x16");
    /// <summary>Accepts ids with and without dashes.</summary>
    public static string Clean(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
}

/// <summary>Reads the library for the apps and keeps what the original schema has no place for.</summary>
public sealed class JellyfinCatalog(string connectionString)
{
    public const long TicksPerSecond = 10_000_000;
    readonly SemaphoreSlim _gate = new(1, 1);
    Snapshot? _snapshot;
    DateTime _loaded;

    async Task<SqliteConnection> OpenAsync() { var c = new SqliteConnection(connectionString); await c.OpenAsync(); return c; }

    static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var x = c.CreateCommand(); x.CommandText = sql;
        foreach (var (name, value) in args) x.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return x;
    }

    public async Task InitializeAsync()
    {
        await using var c = await OpenAsync();
        await Command(c, """
            CREATE TABLE IF NOT EXISTS media_probe(media_id INTEGER PRIMARY KEY,size_bytes INTEGER NOT NULL,modified_utc TEXT NOT NULL,data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS tmdb_seasons(tmdb_id INTEGER NOT NULL,season INTEGER NOT NULL,language TEXT NOT NULL,data TEXT NOT NULL,fetched_utc TEXT NOT NULL,PRIMARY KEY(tmdb_id,season,language));
            CREATE TABLE IF NOT EXISTS tmdb_logos(tmdb_id INTEGER NOT NULL,series INTEGER NOT NULL,language TEXT NOT NULL,url TEXT NOT NULL,fetched_utc TEXT NOT NULL,PRIMARY KEY(tmdb_id,series,language));
            CREATE TABLE IF NOT EXISTS app_user_data(user_id INTEGER NOT NULL,item_key TEXT NOT NULL,favorite INTEGER NOT NULL DEFAULT 0,played INTEGER NOT NULL DEFAULT 0,position_ticks INTEGER NOT NULL DEFAULT 0,last_played_utc TEXT,PRIMARY KEY(user_id,item_key));
            """).ExecuteNonQueryAsync();
    }

    public void Invalidate() => _loaded = default;

    public async Task<Snapshot> GetAsync()
    {
        if (_snapshot is { } ready && DateTime.UtcNow - _loaded < TimeSpan.FromSeconds(5)) return ready;
        await _gate.WaitAsync();
        try
        {
            if (_snapshot is { } fresh && DateTime.UtcNow - _loaded < TimeSpan.FromSeconds(5)) return fresh;
            var started = DateTime.UtcNow;
            _snapshot = await LoadAsync();
            _loaded = started;
            return _snapshot;
        }
        finally { _gate.Release(); }
    }

    async Task<Snapshot> LoadAsync()
    {
        var snapshot = new Snapshot();
        await using var c = await OpenAsync();
        await using (var r = await Command(c, "SELECT l.id,l.name,l.type,(SELECT m.backdrop FROM media m WHERE m.library_id=l.id AND m.backdrop IS NOT NULL ORDER BY m.rating DESC LIMIT 1) FROM libraries l ORDER BY l.id").ExecuteReaderAsync())
            while (await r.ReadAsync()) snapshot.Libraries.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), Text(r, 3)));
        var language = await Command(c, "SELECT value FROM app_settings WHERE key='metadata_language'").ExecuteScalarAsync() as string ?? "pl-PL";
        var seasons = new Dictionary<(int, int), Dictionary<int, SeasonEpisode>>();
        await using (var r = await Command(c, "SELECT tmdb_id,season,data FROM tmdb_seasons WHERE language=$l", ("$l", language)).ExecuteReaderAsync())
            while (await r.ReadAsync())
                seasons[(r.GetInt32(0), r.GetInt32(1))] = (JsonSerializer.Deserialize<List<SeasonEpisode>>(r.GetString(2)) ?? []).DistinctBy(e => e.Number).ToDictionary(e => e.Number);

        var logos = new Dictionary<(int, bool), string>();
        await using (var r = await Command(c, "SELECT tmdb_id,series,url FROM tmdb_logos WHERE language=$l AND url<>''", ("$l", language)).ExecuteReaderAsync())
            while (await r.ReadAsync()) logos[(r.GetInt32(0), r.GetInt32(1) == 1)] = r.GetString(2);
        string? Logo(MediaRow row, bool series) => row.TmdbId is { } id ? logos.GetValueOrDefault((id, series)) : null;

        var rows = new List<(MediaRow Row, ProbeData? Probe)>();
        await using (var r = await Command(c, """
            SELECT m.id,m.library_id,m.path,m.title,m.year,m.overview,m.poster,m.backdrop,m.tmdb_id,m.rating,m.duration,m.genres,m."cast",m.series_title,
                   m.season_number,m.episode_number,m.episode_name,m.is_special,m.size_bytes,m.modified_utc,p.data,m.imdb_id,m.imdb_rating
            FROM media m LEFT JOIN media_probe p ON p.media_id=m.id AND p.size_bytes=m.size_bytes AND p.modified_utc=m.modified_utc WHERE m.kind='video'
            """).ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var modified = DateTime.TryParse(r.GetString(19), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : DateTime.UnixEpoch;
                rows.Add((new MediaRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), Int(r, 4), Text(r, 5), Text(r, 6), Text(r, 7), Int(r, 8), !r.IsDBNull(22) ? r.GetDouble(22) : r.IsDBNull(9) ? null : r.GetDouble(9),
                    Text(r, 10), Text(r, 11), Text(r, 12), Text(r, 13), Int(r, 14), Int(r, 15), Text(r, 16), !r.IsDBNull(17) && r.GetInt32(17) == 1, r.GetInt64(18), modified, Text(r, 21) is { Length: > 0 } imdb ? imdb : null),
                    r.IsDBNull(20) ? null : JsonSerializer.Deserialize<ProbeData>(r.GetString(20))));
            }

        foreach (var (row, probe) in rows.Where(x => x.Row.SeriesTitle == null))
        {
            var movie = new Entry { Id = Ids.Media(row.Id), Type = "Movie", Name = row.Title, Row = row, StateKey = "m:" + row.Id, Overview = row.Overview, Added = row.Modified, Probe = probe, Ticks = Runtime(probe, row), Sort = SortKey(row.Title), Logo = Logo(row, false) };
            snapshot.Movies.Add(movie); snapshot.ById[movie.Id] = movie;
        }
        foreach (var show in rows.Where(x => x.Row.SeriesTitle != null).GroupBy(x => x.Row.LibraryId + "|" + (x.Row.TmdbId?.ToString() ?? Fold(x.Row.SeriesTitle!))))
        {
            var best = show.Select(x => x.Row).OrderByDescending(x => x.Poster != null).ThenBy(x => x.Id).First();
            var name = best.TmdbId != null ? best.Title : best.SeriesTitle!;
            var series = new Entry { Id = Ids.Series(show.Key), Type = "Series", Name = name, Row = best, StateKey = "s:" + show.Key, Overview = best.Overview, Sort = SortKey(name), Logo = Logo(best, true) };
            foreach (var part in show.GroupBy(x => x.Row.Season ?? (x.Row.Special ? 0 : 1)).OrderBy(x => x.Key))
            {
                var season = new Entry { Id = Ids.Season(show.Key, part.Key), Type = "Season", Name = part.Key == 0 ? "Odcinki specjalne" : "Sezon " + part.Key, Row = best, StateKey = $"t:{show.Key}|{part.Key}", Series = series, Number = part.Key, Sort = part.Key.ToString("0000") };
                var info = best.TmdbId is { } tmdb ? seasons.GetValueOrDefault((tmdb, part.Key)) : null;
                foreach (var (row, probe) in part.OrderBy(x => x.Row.Episode ?? int.MaxValue).ThenBy(x => x.Row.Path, StringComparer.Ordinal))
                {
                    var known = row.Episode is { } n ? info?.GetValueOrDefault(n) : null;
                    var episode = new Entry
                    {
                        Id = Ids.Media(row.Id), Type = "Episode", Row = row, StateKey = "m:" + row.Id, Series = series, Season = season, SeasonNumber = part.Key, Number = row.Episode, Added = row.Modified, Probe = probe,
                        Name = known?.Name ?? EpisodeName(row), Overview = known?.Overview, Still = known?.Still,
                        Ticks = Runtime(probe, row) ?? (known?.Runtime is > 0 and var minutes ? minutes * 60 * TicksPerSecond : null),
                    };
                    episode.Sort = $"{series.Sort}|{part.Key:0000}|{row.Episode ?? 99999:00000}";
                    season.Episodes.Add(episode); series.Episodes.Add(episode); snapshot.ById[episode.Id] = episode;
                }
                season.Added = season.Episodes.Max(e => e.Added);
                series.Seasons.Add(season); snapshot.ById[season.Id] = season;
            }
            series.Added = series.Episodes.Max(e => e.Added);
            snapshot.Series.Add(series); snapshot.ById[series.Id] = series;
        }
        return snapshot;
    }

    static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) || r.GetString(i).Length == 0 ? null : r.GetString(i);
    static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    static long? Runtime(ProbeData? probe, MediaRow row)
    {
        if (probe is { Duration: > 0 }) return (long)(probe.Duration * TicksPerSecond);
        var m = Regex.Match(row.Duration ?? "", @"^\d+");
        return m.Success && int.TryParse(m.Value, out var minutes) && minutes > 0 ? minutes * 60 * TicksPerSecond : null;
    }

    /// <summary>File names often carry only release tags after the episode number; those are not a title.</summary>
    static string EpisodeName(MediaRow row)
    {
        var name = Regex.Replace(row.EpisodeName ?? "", @"\[[^\]]*\]", " ");
        name = Regex.Replace(name, @"(?i)(?:^|[\s._(-])(2160p|1080p|1080i|720p|576p|480p|4k|uhd|blu-?ray|brrip|bdrip|web[ ._-]?dl|web[ ._-]?rip|web|hdtv|dvdrip|hdr|dv|x26[45]|h ?26[45]|hevc|av1|xvid|aac|ac3|ddp?\d?|dts|proper|repack|remux|amzn|nf|dsnp|hmax|multi|dual|polish|pl|pldub|dubbing|lektor|napisy)(?:$|[\s._-]).*$", "").Trim(' ', '-', '_', '.', '(');
        return name.Length > 1 ? name : row.Episode is { } n ? "Odcinek " + n : row.Title;
    }

    const string Accents = "ąćęłńóśźżàáâãäåèéêëìíîïòôõöùúûüýñçčďěňřšťůž", Plain = "acelnoszzaaaaaaeeeeiiiioooouuuuynccdenrstuz";
    /// <summary>Lower case without accents: "Żółw" and "zolw" match.</summary>
    public static string Fold(string s) => string.Concat(s.ToLowerInvariant().Select(ch => Accents.IndexOf(ch) is >= 0 and var i ? Plain[i] : ch)).Trim();
    /// <summary>Polish letters sort right after their plain versions.</summary>
    static string SortKey(string s) => Regex.Replace(string.Concat(s.ToLowerInvariant().Select(ch => Accents.IndexOf(ch) is >= 0 and var i ? Plain[i] + "~" : ch.ToString())), @"^[^\p{L}\p{N}]+|^(the|a|an) ", "");

    // --- user state ---

    public async Task<Dictionary<string, UserState>> StatesAsync(long user)
    {
        var all = new Dictionary<string, UserState>();
        await using var c = await OpenAsync();
        await using var r = await Command(c, "SELECT item_key,favorite,played,position_ticks,last_played_utc FROM app_user_data WHERE user_id=$u", ("$u", user)).ExecuteReaderAsync();
        while (await r.ReadAsync()) all[r.GetString(0)] = new(r.GetInt32(1) == 1, r.GetInt32(2) == 1, r.GetInt64(3), Text(r, 4));
        return all;
    }

    /// <summary>Films and episodes watched to the end, by one account or by anyone. Null when there is no such account.</summary>
    public async Task<HashSet<long>?> WatchedAsync(string? login)
    {
        await using var c = await OpenAsync();
        var user = login == null ? null : await Command(c, "SELECT id FROM users WHERE username=$n COLLATE NOCASE", ("$n", login)).ExecuteScalarAsync();
        if (login != null && user == null) return null;
        var all = new HashSet<long>();
        await using var r = await Command(c, """
            SELECT CAST(substr(item_key,3) AS INTEGER) FROM app_user_data WHERE played=1 AND item_key LIKE 'm:%' AND ($u IS NULL OR user_id=$u)
            UNION SELECT media_id FROM watch_history WHERE completed=1 AND ($u IS NULL OR user_id=$u)
            """, ("$u", user)).ExecuteReaderAsync();
        while (await r.ReadAsync()) all.Add(r.GetInt64(0));
        return all;
    }

    public async Task SetFavoriteAsync(long user, string key, bool on)
    {
        await using var c = await OpenAsync();
        await Command(c, "INSERT INTO app_user_data(user_id,item_key,favorite)VALUES($u,$k,$v) ON CONFLICT(user_id,item_key) DO UPDATE SET favorite=excluded.favorite", ("$u", user), ("$k", key), ("$v", on ? 1 : 0)).ExecuteNonQueryAsync();
    }

    public async Task SetStateAsync(long user, IEnumerable<string> keys, bool played, long position, DateTimeOffset? when)
    {
        await using var c = await OpenAsync();
        await using var tx = c.BeginTransaction();
        foreach (var key in keys)
        {
            var x = Command(c, """
                INSERT INTO app_user_data(user_id,item_key,played,position_ticks,last_played_utc)VALUES($u,$k,$p,$t,$w)
                ON CONFLICT(user_id,item_key) DO UPDATE SET played=excluded.played,position_ticks=excluded.position_ticks,last_played_utc=COALESCE(excluded.last_played_utc,last_played_utc)
                """, ("$u", user), ("$k", key), ("$p", played ? 1 : 0), ("$t", position), ("$w", when?.UtcDateTime.ToString("O")));
            x.Transaction = tx;
            await x.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    /// <summary>Watched elsewhere. Never takes anything back: what happened here later wins. Returns how many titles changed.</summary>
    public async Task<int> ImportWatchedAsync(long user, IEnumerable<Kinora.Plugins.WatchedItem> items, string source)
    {
        var known = (await GetAsync()) is var all ? all.Movies.Concat(all.Series.SelectMany(s => s.Episodes)).ToDictionary(e => e.Row.Id) : [];
        var states = await StatesAsync(user);
        var count = 0;
        await using var c = await OpenAsync();
        await using var tx = c.BeginTransaction();
        foreach (var item in items)
        {
            if (!known.TryGetValue(item.MediaId, out var entry) || !item.Completed && item.Position <= TimeSpan.Zero) continue;
            var when = item.When is { } w ? w.ToUniversalTime() is var utc && utc > DateTime.UtcNow ? DateTime.UtcNow : utc : (DateTime?)null;
            var old = states.GetValueOrDefault(entry.StateKey);
            var before = DateTime.TryParse(old?.LastPlayed, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null;
            if (before != null ? !(when > before) : old is { Played: true } or { PositionTicks: > 0 }) continue;
            var played = item.Completed || old?.Played == true;
            var length = entry.Ticks is { } ticks ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero;
            // Without a date it is marked as watched, but it has no place in the history.
            var x = Command(c, """
                INSERT INTO app_user_data(user_id,item_key,played,position_ticks,last_played_utc)VALUES($u,$k,$p,$t,$w)
                ON CONFLICT(user_id,item_key) DO UPDATE SET played=excluded.played,position_ticks=excluded.position_ticks,last_played_utc=COALESCE(excluded.last_played_utc,last_played_utc);
                INSERT INTO watch_history(user_id,media_id,device_name,device_type,platform,client_name,started_utc,ended_utc,watched_seconds,duration_seconds,completed)
                SELECT $u,$m,$s,'import',$s,$s,$b,$w,$ws,$ds,$c WHERE $w IS NOT NULL
                """, ("$u", user), ("$k", entry.StateKey), ("$p", played ? 1 : 0), ("$t", Math.Max(0, item.Position.Ticks)), ("$w", when?.ToString("O")), ("$m", entry.Row.Id), ("$s", source),
                ("$b", when is { } end ? (end - (item.Completed ? length : item.Position)).ToString("O") : null), ("$ws", (item.Completed ? length : item.Position).TotalSeconds), ("$ds", length.TotalSeconds), ("$c", item.Completed ? 1 : 0));
            x.Transaction = tx;
            await x.ExecuteNonQueryAsync();
            states[entry.StateKey] = new(old?.Favorite == true, played, item.Position.Ticks, (when ?? before)?.ToString("O"));
            count++;
        }
        await tx.CommitAsync();
        return count;
    }

    // --- file details and episode names, filled in by the background worker ---

    public async Task SaveProbeAsync(long id, ProbeData data)
    {
        await using var c = await OpenAsync();
        await Command(c, "INSERT OR REPLACE INTO media_probe(media_id,size_bytes,modified_utc,data) SELECT id,size_bytes,modified_utc,$d FROM media WHERE id=$i", ("$i", id), ("$d", JsonSerializer.Serialize(data))).ExecuteNonQueryAsync();
    }

    public async Task<List<(long Id, string Path)>> WithoutProbeAsync(int limit)
    {
        var list = new List<(long, string)>();
        await using var c = await OpenAsync();
        await using var r = await Command(c, "SELECT m.id,m.path FROM media m LEFT JOIN media_probe p ON p.media_id=m.id AND p.size_bytes=m.size_bytes AND p.modified_utc=m.modified_utc WHERE m.kind='video' AND (p.media_id IS NULL OR json_extract(p.data,'$.Container') IS NULL OR p.data LIKE '%mpeg4%' AND EXISTS(SELECT 1 FROM json_each(p.data,'$.Streams') s WHERE json_extract(s.value,'$.Type')='Video' AND json_extract(s.value,'$.Codec') LIKE '%mpeg4%' AND json_extract(s.value,'$.Uneven') IS NULL)) ORDER BY m.id LIMIT $l", ("$l", limit)).ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetInt64(0), r.GetString(1)));
        return list;
    }

    /// <summary>Seasons never fetched, or fetched over a day ago and still missing one of our episodes.</summary>
    public async Task<List<(int Tmdb, int Season)>> SeasonsToFetchAsync(string language)
    {
        var list = new List<(int, int)>();
        await using var c = await OpenAsync();
        await using var r = await Command(c, """
            SELECT DISTINCT m.tmdb_id,m.season_number FROM media m LEFT JOIN tmdb_seasons s ON s.tmdb_id=m.tmdb_id AND s.season=m.season_number AND s.language=$l
            WHERE m.series_title IS NOT NULL AND m.tmdb_id IS NOT NULL AND m.season_number IS NOT NULL
              AND (s.data IS NULL OR (s.fetched_utc<$old AND m.episode_number IS NOT NULL AND s.data NOT LIKE '%"Number":'||m.episode_number||',%'))
            """, ("$l", language), ("$old", DateTime.UtcNow.AddDays(-1).ToString("O"))).ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.GetInt32(1)));
        return list;
    }

    public async Task SaveSeasonAsync(int tmdb, int season, string language, List<SeasonEpisode> episodes)
    {
        await using var c = await OpenAsync();
        await Command(c, "INSERT OR REPLACE INTO tmdb_seasons(tmdb_id,season,language,data,fetched_utc)VALUES($t,$s,$l,$d,$n)", ("$t", tmdb), ("$s", season), ("$l", language), ("$d", JsonSerializer.Serialize(episodes)), ("$n", DateTime.UtcNow.ToString("O"))).ExecuteNonQueryAsync();
    }

    /// <summary>Titles never asked about, and those that had no logo a month ago.</summary>
    public async Task<List<(int Tmdb, bool Series)>> LogosToFetchAsync(string language, int limit)
    {
        var list = new List<(int, bool)>();
        await using var c = await OpenAsync();
        await using var r = await Command(c, """
            SELECT m.tmdb_id,m.series_title IS NOT NULL AS series FROM media m
            LEFT JOIN tmdb_logos g ON g.tmdb_id=m.tmdb_id AND g.series=(m.series_title IS NOT NULL) AND g.language=$l
            WHERE m.kind='video' AND m.tmdb_id IS NOT NULL AND (g.url IS NULL OR (g.url='' AND g.fetched_utc<$old))
            GROUP BY m.tmdb_id,series ORDER BY MAX(m.id) DESC LIMIT $n
            """, ("$l", language), ("$old", DateTime.UtcNow.AddDays(-30).ToString("O")), ("$n", limit)).ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.GetInt32(1) == 1));
        return list;
    }

    public async Task SaveLogoAsync(int tmdb, bool series, string language, string url)
    {
        await using var c = await OpenAsync();
        await Command(c, "INSERT OR REPLACE INTO tmdb_logos(tmdb_id,series,language,url,fetched_utc)VALUES($t,$s,$l,$u,$n)", ("$t", tmdb), ("$s", series ? 1 : 0), ("$l", language), ("$u", url), ("$n", DateTime.UtcNow.ToString("O"))).ExecuteNonQueryAsync();
    }

    public async Task RemoveOrphansAsync()
    {
        await using var c = await OpenAsync();
        await Command(c, "DELETE FROM media_probe WHERE media_id NOT IN(SELECT id FROM media);DELETE FROM app_user_data WHERE item_key LIKE 'm:%' AND CAST(substr(item_key,3) AS INTEGER) NOT IN(SELECT id FROM media)").ExecuteNonQueryAsync();
    }
}

/// <summary>Runs FFmpeg tools at low priority so they never compete with playback.</summary>
public static class LowPriority
{
    public static Process Start(string tool, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo { FileName = Environment.GetEnvironmentVariable($"KINORA_{tool.ToUpperInvariant()}_PATH") ?? tool, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Nie udało się uruchomić " + tool + ".");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already finished */ }
        return process;
    }

    public static async Task<(int Code, string Output, string Error)> RunAsync(string tool, IEnumerable<string> args, TimeSpan limit, CancellationToken cancel = default)
    {
        using var process = Start(tool, args);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(limit);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); return (process.ExitCode, await output, await error); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch { } throw; }
    }
}

public static class FileDetails
{
    public static async Task<ProbeData> ReadAsync(string path, CancellationToken cancel = default)
    {
        try
        {
            var (code, output, _) = await LowPriority.RunAsync("ffprobe", ["-v", "error", "-show_format", "-show_streams", "-of", "json", path], TimeSpan.FromSeconds(30), cancel);
            if (code != 0) return new(0, [], "");
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            double duration = 0;
            if (root.TryGetProperty("format", out var format)) double.TryParse(Str(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            var streams = new List<ProbeStream>();
            if (root.TryGetProperty("streams", out var all))
                foreach (var s in all.EnumerateArray())
                {
                    var type = Str(s, "codec_type") switch { "video" => "Video", "audio" => "Audio", "subtitle" => "Subtitle", _ => null };
                    var flags = s.TryGetProperty("disposition", out var d) ? d : default;
                    if (type == null || (type == "Video" && Flag(flags, "attached_pic"))) continue;
                    var tags = s.TryGetProperty("tags", out var t) ? t : default;
                    var pixel = Str(s, "pix_fmt") ?? "";
                    var language = Str(tags, "language");
                    streams.Add(new(Num(s, "index") ?? 0, type, Codec(Str(s, "codec_name")), language is "und" or "unknown" ? null : language, Str(tags, "title"), Num(s, "width"), Num(s, "height"),
                        type == "Video" ? Range(s) : null, type == "Video" ? pixel.Contains("p10") ? 10 : pixel.Contains("p12") ? 12 : 8 : null,
                        Num(s, "channels"), Str(s, "channel_layout"), Str(s, "profile"), Flag(flags, "default"), Flag(flags, "forced")));
                }
            var video = streams.FindIndex(IsMpeg4);
            if (video >= 0) streams[video] = streams[video] with { Uneven = await UnevenAsync(path, streams[video].Index, cancel) };
            return new(duration, streams, Container(Str(format, "format_name")));
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancel.IsCancellationRequested) { return new(0, [], ""); }
    }

    static bool IsMpeg4(ProbeStream s) => s.Type == "Video" && s.Codec?.Contains("mpeg4") == true;
    /// <summary>Read by a server that did not check the frames yet.</summary>
    public static bool Outdated(ProbeData data) => data.Streams.Any(s => IsMpeg4(s) && s.Uneven == null);

    /// <summary>DivX and Xvid files often keep two frames in one packet followed by an empty one, and AVI has no times for reordered frames. The first 20 seconds tell.</summary>
    static async Task<bool> UnevenAsync(string path, int index, CancellationToken cancel)
    {
        try
        {
            var (_, output, _) = await LowPriority.RunAsync("ffprobe", ["-v", "error", "-select_streams", index.ToString(), "-read_intervals", "%+20", "-show_entries", "packet=pts_time,size", "-of", "csv=p=0", path], TimeSpan.FromSeconds(30), cancel);
            var packets = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split(',')).Where(p => p.Length >= 2).ToList();
            var bad = packets.Count(p => p[0] is "N/A" or "" || int.TryParse(p[1], out var size) && size < 20);
            return bad > packets.Count * 0.02;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancel.IsCancellationRequested) { return false; }
    }

    static string Container(string? format) => format?.Split(',')[0] switch { "matroska" => "mkv", "mov" => "mp4", "mpegts" => "ts", "asf" => "wmv", "mpeg" => "mpg", var x => x ?? "" };
    static string? Codec(string? name) => name switch { "hdmv_pgs_subtitle" => "PGSSUB", "dvd_subtitle" => "DVDSUB", "dvb_subtitle" => "DVBSUB", _ => name };
    static string Range(JsonElement s)
    {
        if (s.TryGetProperty("side_data_list", out var list) && list.EnumerateArray().Any(x => (Str(x, "side_data_type") ?? "").StartsWith("DOVI"))) return "DOVI";
        return Str(s, "color_transfer") switch { "smpte2084" => "HDR10", "arib-std-b67" => "HLG", _ => "SDR" };
    }
    static string? Str(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static int? Num(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    static bool Flag(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && Num(e, key) == 1;
}

/// <summary>Quietly completes what the apps show: exact length, tracks and episode names. One file at a time.</summary>
sealed class JellyfinDetailsWorker(JellyfinCatalog catalog, Database db, IServiceProvider services, ILogger<JellyfinDetailsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
            while (true)
            {
                try
                {
                    var changed = 0;
                    var language = await db.GetSettingAsync("metadata_language") ?? "pl-PL";
                    foreach (var (tmdb, season) in await catalog.SeasonsToFetchAsync(language))
                    {
                        if (await services.GetRequiredService<TmdbMetadata>().SeasonAsync(tmdb, season, language, stop) is not { } episodes) continue;
                        await catalog.SaveSeasonAsync(tmdb, season, language, episodes);
                        changed++;
                        await Task.Delay(300, stop);
                    }
                    if (changed > 0) catalog.Invalidate();
                    for (var batch = await catalog.WithoutProbeAsync(50); batch.Count > 0; batch = await catalog.WithoutProbeAsync(50))
                        foreach (var (id, path) in batch)
                        {
                            await catalog.SaveProbeAsync(id, await FileDetails.ReadAsync(path, stop));
                            changed++;
                            await Task.Delay(200, stop);
                        }
                    foreach (var (tmdb, series) in await catalog.LogosToFetchAsync(language, 100))
                    {
                        // No key or no connection: the next round tries again.
                        if (await services.GetRequiredService<TmdbMetadata>().LogoAsync(tmdb, series, language, stop) is not { } logo) break;
                        await catalog.SaveLogoAsync(tmdb, series, language, logo);
                        changed++;
                        await Task.Delay(100, stop);
                    }
                    await catalog.RemoveOrphansAsync();
                    if (changed > 0) catalog.Invalidate();
                }
                catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Uzupełnianie danych dla aplikacji nie powiodło się"); }
                await Task.Delay(TimeSpan.FromSeconds(15), stop);
            }
        }
        catch (OperationCanceledException) { }
    }
}
