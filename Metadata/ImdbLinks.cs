using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using KINORA.Server;
using Microsoft.Data.Sqlite;

static class ImdbId
{
    /// <summary>tt1234567 from a link, a tag such as [imdbid-tt1234567] or plain text.</summary>
    public static string? Find(string? text) => text != null && Regex.Match(text, @"(?<![A-Za-z0-9])tt(?!0+(?!\d))\d{7,9}(?!\d)") is { Success: true } m ? m.Value : null;

    /// <summary>The number in the names of the file and its folders, or in an .nfo file next to it. An episode's own .nfo names the episode, so only tvshow.nfo counts for series.</summary>
    public static string? OfFile(string path, bool series)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder == null) return null;
        var top = series ? EpisodeParser.SeriesDirectory(path) : folder;
        if (Find(Path.GetFileName(top)) is { } tagged) return tagged;
        if (!series && Find(Path.GetFileName(path)) is { } named) return named;
        string[] notes = series ? [Path.Combine(top, "tvshow.nfo")] : [Path.ChangeExtension(path, ".nfo"), Path.Combine(folder, "movie.nfo")];
        foreach (var note in notes)
            try { if (new FileInfo(note) is { Exists: true, Length: < 1_000_000 } && Find(File.ReadAllText(note)) is { } id) return id; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        return null;
    }
}

/// <summary>Connects library entries with IMDb and keeps their IMDb ratings fresh. The ratings file is about 8 MB and is read straight through, without a copy in the database.</summary>
sealed class ImdbRatings(string connectionString, string dataDir, IHttpClientFactory http, IServiceProvider services, ILogger<ImdbRatings> logger) : BackgroundService
{
    static readonly TimeSpan Fresh = TimeSpan.FromDays(7);
    readonly string _file = Path.Combine(dataDir, "imdb", "title.ratings.tsv.gz");
    volatile bool _force = true; // after a restart the ratings are applied once from the file on the disk
    DateTime _pause;
    string? _error;

    public void Refresh() { _pause = default; _force = true; if (File.Exists(_file)) File.SetLastWriteTimeUtc(_file, DateTime.UnixEpoch); }

    public async Task<object> StatusAsync()
    {
        await using var c = await OpenAsync();
        await using var r = await Command(c, "SELECT COUNT(DISTINCT imdb_id),COUNT(DISTINCT CASE WHEN imdb_votes>0 THEN imdb_id END) FROM media WHERE imdb_id<>''").ExecuteReaderAsync();
        await r.ReadAsync();
        return new { linked = r.GetInt32(0), rated = r.GetInt32(1), updatedUtc = File.Exists(_file) && File.GetLastWriteTimeUtc(_file) is { Year: > 2000 } at ? at : (DateTime?)null, error = _error };
    }

    async Task<SqliteConnection> OpenAsync() { var c = new SqliteConnection(connectionString); await c.OpenAsync(); return c; }
    static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object Value)[] values)
    {
        var x = c.CreateCommand(); x.CommandText = sql;
        foreach (var (name, value) in values) x.Parameters.AddWithValue(name, value);
        return x;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
            await MoveCatalogAsync(stop);
            while (true)
            {
                if (DateTime.UtcNow >= _pause)
                    try { await LinkAsync(stop); await RateAsync(stop); _error = null; }
                    catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
                    {
                        _error = "Nie udało się pobrać ocen IMDb. Następna próba za godzinę.";
                        _pause = DateTime.UtcNow.AddHours(1);
                        logger.LogWarning(e, "Oceny IMDb nie zostały pobrane");
                    }
                await Task.Delay(TimeSpan.FromSeconds(15), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Older versions kept the whole IMDb catalogue in the main database and so in every backup. It is downloaded again into its own file.</summary>
    async Task MoveCatalogAsync(CancellationToken stop)
    {
        try
        {
            await using var c = await OpenAsync();
            if (await Command(c, "SELECT 1 FROM sqlite_master WHERE name='imdb_titles'").ExecuteScalarAsync(stop) == null) return;
            var used = await Command(c, "SELECT 1 FROM imdb_titles LIMIT 1").ExecuteScalarAsync(stop) != null;
            await using var x = Command(c, "DROP TABLE imdb_titles;DROP TABLE IF EXISTS imdb_ratings;VACUUM");
            x.CommandTimeout = 0;
            await x.ExecuteNonQueryAsync(stop);
            if (used) await services.GetRequiredService<ImdbCatalog>().StartAsync(stop);
        }
        catch (SqliteException e) { logger.LogWarning(e, "Nie udało się przenieść katalogu IMDb"); }
    }

    /// <summary>Asks TMDB for the IMDb number of every title that has none yet; an empty text means that TMDB does not know it.</summary>
    async Task LinkAsync(CancellationToken stop)
    {
        var titles = new List<(int Id, bool Series)>();
        await using var c = await OpenAsync();
        await using (var r = await Command(c, "SELECT DISTINCT tmdb_id,media_type<>'movie' FROM media WHERE tmdb_id IS NOT NULL AND imdb_id IS NULL").ExecuteReaderAsync(stop))
            while (await r.ReadAsync(stop)) titles.Add((r.GetInt32(0), r.GetBoolean(1)));
        if (titles.Count == 0) return;
        var tmdb = services.GetRequiredService<TmdbMetadata>();
        foreach (var (id, series) in titles)
        {
            if (await tmdb.ImdbIdAsync(id, series, stop) is not { } found) return; // no key or no connection: the next round tries again
            await Command(c, "UPDATE media SET imdb_id=$i WHERE tmdb_id=$t AND imdb_id IS NULL AND (media_type<>'movie')=$s", ("$i", found), ("$t", id), ("$s", series ? 1 : 0)).ExecuteNonQueryAsync(stop);
            await Task.Delay(100, stop);
        }
    }

    async Task RateAsync(CancellationToken stop)
    {
        await using var c = await OpenAsync();
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var missing = false;
        await using (var r = await Command(c, "SELECT imdb_id,MIN(imdb_votes IS NOT NULL) FROM media WHERE imdb_id<>'' GROUP BY imdb_id").ExecuteReaderAsync(stop))
            while (await r.ReadAsync(stop)) { wanted.Add(r.GetString(0)); missing |= r.GetInt32(1) == 0; }
        var stale = !File.Exists(_file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(_file) > Fresh;
        if (wanted.Count == 0 || !missing && !stale && !_force) return;
        if (stale) await DownloadAsync(http.CreateClient("imdb"), _file, stop);
        var found = new List<(string Id, double Rating, int Votes)>();
        await using (var input = File.OpenRead(_file))
        await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
            while (await reader.ReadLineAsync(stop) is { } line)
            {
                var tab = line.IndexOf('\t');
                if (tab < 0 || !wanted.Contains(line[..tab])) continue;
                var p = line.Split('\t');
                if (p.Length >= 3 && double.TryParse(p[1], CultureInfo.InvariantCulture, out var rating) && int.TryParse(p[2], out var votes)) found.Add((p[0], rating, votes));
            }
        await using var tx = await c.BeginTransactionAsync(stop);
        async Task Set(string sql, params (string, object)[] values) { await using var x = Command(c, sql, values); x.Transaction = (SqliteTransaction)tx; await x.ExecuteNonQueryAsync(stop); }
        foreach (var (id, rating, votes) in found) await Set("UPDATE media SET imdb_rating=$r,imdb_votes=$v WHERE imdb_id=$i", ("$r", rating), ("$v", votes), ("$i", id));
        await Set("UPDATE media SET imdb_votes=0 WHERE imdb_id<>'' AND imdb_votes IS NULL");
        await tx.CommitAsync(stop);
        _force = false;
    }

    public static async Task DownloadAsync(HttpClient client, string file, CancellationToken stop)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var part = file + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            using var response = await client.GetAsync("https://datasets.imdbws.com/" + Path.GetFileName(file), HttpCompletionOption.ResponseHeadersRead, stop);
            response.EnsureSuccessStatusCode();
            await using (var output = File.Create(part)) await response.Content.CopyToAsync(output, stop);
            File.Move(part, file, true);
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
}
