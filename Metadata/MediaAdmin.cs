using System.Text.RegularExpressions;
using KINORA.Server;
using Microsoft.Data.Sqlite;

sealed record MediaEdit(string? Title, int? Year, string? Overview, string? Genres, string? Cast, string? ImdbId);
sealed record ImdbChoice(string? ImdbId);
sealed record HiddenPath(string? Path);

/// <summary>Deleting, editing and comparing library entries in the panel. Everything is under /api/v1/admin/, so only an administrator gets here.</summary>
static class MediaAdmin
{
    static readonly HashSet<string> Beside = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".sub", ".idx", ".ass", ".ssa", ".vtt", ".sup", ".smi", ".txt", ".nfo", ".jpg", ".jpeg", ".png", ".webp", ".tbn" };

    public static void MapMediaAdmin(this WebApplication app, string connectionString, Database db, EventLogStore events)
    {
        async Task<SqliteConnection> OpenAsync() { var c = new SqliteConnection(connectionString); await c.OpenAsync(); return c; }

        app.MapGet("/api/v1/admin/media/duplicates", async (int? page, JellyfinCatalog catalog) =>
        {
            var groups = Groups(await catalog.GetAsync());
            const int size = 20;
            var pages = Math.Max(1, (groups.Count + size - 1) / size);
            var at = Math.Clamp(page ?? 1, 1, pages);
            return Results.Ok(new
            {
                page = at, totalPages = pages, total = groups.Count,
                spareBytes = groups.Sum(g => g.Sum(e => e.Row.Size) - g.Max(e => e.Row.Size)),
                items = groups.Skip((at - 1) * size).Take(size).Select(g => new { title = Name(g[0]), poster = g[0].Row.Poster, files = g.Select(FileInfoOf) })
            });
        });

        // What exactly would disappear; the panel shows it before asking.
        app.MapGet("/api/v1/admin/media/{id:long}/removal", async (long id, JellyfinCatalog catalog, Trash trash) =>
        {
            catalog.Invalidate();
            var all = await catalog.GetAsync();
            if (Entries(all).FirstOrDefault(e => e.Row.Id == id) is not { } entry) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            var copies = Groups(all).FirstOrDefault(g => g.Any(e => e.Row.Id == id))?.Where(e => e.Row.Id != id).Select(FileInfoOf).ToList() ?? [];
            var path = entry.Row.Path;
            return Results.Ok(new { title = Name(entry), file = FileInfoOf(entry), exists = File.Exists(path), extra = Companions(path), copies, canDelete = CanWrite(Path.GetDirectoryName(path)!), trashDays = await trash.DaysAsync() });
        });

        app.MapDelete("/api/v1/admin/media/{id:long}", async (long id, bool? disk, JellyfinCatalog catalog, TrickplayService trickplay, Trash trash) =>
        {
            catalog.Invalidate();
            var all = await catalog.GetAsync();
            if (Entries(all).FirstOrDefault(e => e.Row.Id == id) is not { } entry) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            var path = entry.Row.Path;
            var heir = Groups(all).FirstOrDefault(g => g.Any(e => e.Row.Id == id))?.FirstOrDefault(e => e.Row.Id != id)?.Row.Id;
            var left = new List<string>();
            if (disk == true)
            {
                var root = RootOf(await db.GetPathsAsync(entry.Row.LibraryId), path);
                if (root == null) return Results.BadRequest(new { error = "Plik leży poza folderami biblioteki. Niczego nie usunięto." });
                // A disconnected disk looks like a missing file; the entry has to survive that.
                if (!File.Exists(path)) return Results.Conflict(new { error = "Nie widać tego pliku na dysku. Sprawdź, czy dysk jest podłączony. Niczego nie usunięto." });
                var extra = Companions(path);
                try
                {
                    if (await trash.DaysAsync() > 0) left = await trash.PutAsync(id, Name(entry), root, path, extra, entry.Row.Size, heir);
                    else
                    {
                        File.Delete(path);
                        foreach (var file in extra)
                            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add(file); }
                        Trash.RemoveEmpty(Path.GetDirectoryName(path)!, root);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    await events.WriteAsync("warning", "library", "Nie udało się usunąć pliku", $"{path}: {e.Message}");
                    return Results.Conflict(new { error = ReadOnlyHint });
                }
                if (await trash.DaysAsync() > 0)
                {
                    catalog.Invalidate();
                    await events.WriteAsync("warning", "library", "Przeniesiono film do kosza", $"{Name(entry)}: {path}");
                    return Results.Ok(new { status = "trashed", left });
                }
            }
            await using (var c = await OpenAsync())
            await using (var tx = c.BeginTransaction())
            {
                var x = c.CreateCommand();
                x.Transaction = tx;
                x.Parameters.AddWithValue("$i", id); x.Parameters.AddWithValue("$k", "m:" + id); x.Parameters.AddWithValue("$p", path); x.Parameters.AddWithValue("$h", heir is { } h ? "m:" + h : DBNull.Value);
                x.CommandText = (heir != null ? "UPDATE OR IGNORE app_user_data SET item_key=$h WHERE item_key=$k;" : "") // the other copy remembers what was watched
                    + (disk == true ? "" : "INSERT OR IGNORE INTO hidden_paths(path,added_utc)VALUES($p,CURRENT_TIMESTAMP);")
                    + Trash.ForgetSql;
                await x.ExecuteNonQueryAsync();
                await tx.CommitAsync();
            }
            catalog.Invalidate();
            trickplay.DeleteCache(id);
            if (disk == true) PlaybackFiles.ForgetDownloaded(path);
            await events.WriteAsync("warning", "library", disk == true ? "Usunięto film z dysku" : "Usunięto film z biblioteki", $"{Name(entry)}: {path}");
            return Results.Ok(new { status = disk == true ? "deleted" : "hidden", left });
        });

        app.MapPut("/api/v1/admin/media/{id:long}", async (long id, MediaEdit r, JellyfinCatalog catalog) =>
        {
            if (await db.GetMediaForMetadataAsync(id) is not { } media) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            var title = r.Title?.Trim() ?? "";
            if (title.Length is < 1 or > 200) return Results.BadRequest(new { error = "Tytuł musi mieć od 1 do 200 znaków." });
            if (r.Year is < 1888 or > 2100) return Results.BadRequest(new { error = "Podaj rok od 1888 do 2100 albo zostaw puste pole." });
            if (r.Overview?.Length > 5000 || r.Genres?.Length > 500 || r.Cast?.Length > 2000) return Results.BadRequest(new { error = "Tekst jest za długi." });
            var imdb = Number(r.ImdbId);
            if (imdb == null && !string.IsNullOrWhiteSpace(r.ImdbId)) return Results.BadRequest(new { error = BadNumber });
            await using var c = await OpenAsync();
            await using var tx = c.BeginTransaction();
            var files = media.IsSeries ? await db.SameSeriesAsync(id) : [id];
            foreach (var file in files)
            {
                var x = c.CreateCommand();
                x.Transaction = tx;
                x.CommandText = """
                    UPDATE media SET title=$t,year=$y,overview=$o,genres=$g,"cast"=$c,edited=1,
                      imdb_rating=CASE WHEN COALESCE(imdb_id,'')=COALESCE($m,'') THEN imdb_rating END,imdb_votes=CASE WHEN COALESCE(imdb_id,'')=COALESCE($m,'') THEN imdb_votes END,
                      imdb_id=CASE WHEN COALESCE(imdb_id,'')=COALESCE($m,'') THEN imdb_id ELSE $m END WHERE id=$i
                    """;
                foreach (var (name, value) in new (string, object?)[] { ("$t", title), ("$y", r.Year), ("$o", Text(r.Overview)), ("$g", List(r.Genres)), ("$c", List(r.Cast)), ("$m", imdb), ("$i", file) }) x.Parameters.AddWithValue(name, value ?? DBNull.Value);
                await x.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            catalog.Invalidate();
            return Results.Ok(new { status = "saved", files = files.Count });
        });

        // All data of the title with this IMDb number, without searching.
        app.MapPost("/api/v1/admin/media/{id:long}/imdb", async (long id, ImdbChoice r, TmdbMetadata tmdb, ImdbCatalog imdb, JellyfinCatalog catalog, CancellationToken ct) =>
        {
            if (await db.GetMediaForMetadataAsync(id) is not { } media) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            if (Number(r.ImdbId) is not { } number) return Results.BadRequest(new { error = BadNumber });
            var found = await tmdb.ByImdbAsync(number, media.IsSeries, ct);
            if (found == null && await imdb.ByIdAsync(number) is { } hit) found = hit.ToResult(media.IsSeries);
            if (found == null) return Results.NotFound(new { error = tmdb.LastError ?? $"Nie znaleziono danych dla numeru {number}. Sprawdź numer albo wpisz dane ręcznie." });
            var files = found.IsSeries ? await db.SameSeriesAsync(id) : [id];
            foreach (var file in files) await db.SaveMetadataAsync(file, found, true);
            catalog.Invalidate();
            return Results.Ok(new { status = "identified", files = files.Count, metadata = found });
        });

        app.MapGet("/api/v1/admin/media/hidden", async () => Results.Ok(new { items = (await db.HiddenPathsAsync()).Order(StringComparer.OrdinalIgnoreCase) }));
        app.MapPost("/api/v1/admin/media/hidden/restore", async (HiddenPath r) =>
        {
            await using var c = await OpenAsync();
            var x = c.CreateCommand();
            x.CommandText = "DELETE FROM hidden_paths WHERE path=$p";
            x.Parameters.AddWithValue("$p", r.Path ?? "");
            return await x.ExecuteNonQueryAsync() > 0 ? Results.Ok(new { status = "restored" }) : Results.NotFound(new { error = "Tego pliku nie ma na liście." });
        });
    }

    const string BadNumber = "Podaj numer IMDb, na przykład tt0133093.";
    const string ReadOnlyHint = "Serwer nie ma prawa usuwać plików w tym folderze. W Dockerze usuń „:ro” przy tym folderze w docker-compose.yml i sprawdź uprawnienia użytkownika kontenera. Niczego nie usunięto.";

    static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    static string? List(string? s) => Text(string.Join(", ", (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
    static string? Number(string? s) => ImdbId.Find(s) ?? ImdbId.Find("tt" + s?.Trim());

    internal static IEnumerable<Entry> Entries(Snapshot all) => all.Movies.Concat(all.Series.SelectMany(s => s.Episodes));
    internal static string Name(Entry e) => e.Type == "Episode" ? $"{e.Series!.Name} S{e.SeasonNumber:00}E{e.Number:00}" : e.Name + (e.Row.Year is { } y ? $" ({y})" : "");

    /// <summary>The same film, or the same episode, in more than one file. Parts of one film (CD1, CD2) are not copies.</summary>
    internal static List<List<Entry>> Groups(Snapshot all)
    {
        static string Part(Entry e) => Regex.Match(Path.GetFileNameWithoutExtension(e.Row.Path), @"(?i)(?<![a-z])(?:cd|dis[ck]|dvd|part|pt|cz|czesc|część)[ ._-]?(\d{1,2})(?!\d)").Groups[1].Value;
        // Films unknown to TMDB have no year in the library, only in the name of the folder or the file.
        static int? Year(Entry e) => e.Row.Year ?? new[] { Path.GetFileName(Path.GetDirectoryName(e.Row.Path)), Path.GetFileNameWithoutExtension(e.Row.Path) }
            .Select(n => Regex.Match(n ?? "", @"(?<!\d)(?:19|20)\d\d(?!\d)", RegexOptions.RightToLeft)).Where(m => m.Success).Select(m => (int?)int.Parse(m.Value)).FirstOrDefault();
        static string? Key(Entry e)
        {
            var title = e.Row.TmdbId is { } tmdb ? "#" + tmdb : e.Type == "Episode" ? e.Series!.Name.ToLowerInvariant() : Year(e) is { } y ? e.Name.ToLowerInvariant() + "|" + y : null;
            if (e.Type != "Episode") return title == null ? null : $"f|{title}|{Part(e)}";
            return e.Number is { } n ? $"o|{title}|{e.SeasonNumber}|{n}|{Part(e)}" : null;
        }
        return Entries(all).Select(e => (Key: Key(e), Entry: e)).Where(x => x.Key != null).GroupBy(x => x.Key).Where(g => g.Count() > 1)
            .Select(g => g.Select(x => x.Entry).OrderByDescending(e => e.Row.Size).ToList()).OrderBy(g => Name(g[0]), StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static object FileInfoOf(Entry e)
    {
        var video = e.Probe?.Streams.FirstOrDefault(s => s.Type == "Video");
        var sound = e.Probe?.Streams.Where(s => s.Type == "Audio").Select(s => s.Language).Where(l => !string.IsNullOrEmpty(l)).Distinct() ?? [];
        return new { id = e.Row.Id, path = e.Row.Path, sizeBytes = e.Row.Size, width = video?.Width, height = video?.Height, codec = video?.Codec, range = video?.Range, languages = string.Join(", ", sound), minutes = e.Probe is { Duration: > 0 } p ? (int?)Math.Round(p.Duration / 60) : null };
    }

    /// <summary>Subtitles, descriptions and pictures that belong to this file only: "Film.pl.srt" goes with "Film.mkv", "Film.2160p.srt" stays with "Film.2160p.mkv".</summary>
    internal static List<string> Companions(string path)
    {
        try
        {
            var files = Directory.EnumerateFiles(Path.GetDirectoryName(path)!).ToList();
            static bool Owns(string video, string file)
            {
                var stem = Path.GetFileNameWithoutExtension(video);
                var name = Path.GetFileName(file);
                return name.Length > stem.Length && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && name[stem.Length] is '.' or '-' or '_' or ' ';
            }
            var length = Path.GetFileNameWithoutExtension(path).Length;
            var others = files.Where(f => ScanCoordinator.IsVideo(f) && Path.GetFullPath(f) != path && Path.GetFileNameWithoutExtension(f).Length >= length).ToList();
            return files.Where(f => Beside.Contains(Path.GetExtension(f)) && Owns(path, f) && !others.Any(o => Owns(o, f))).Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The folder of the library that holds this file.</summary>
    internal static string? RootOf(List<string> folders, string path) => folders.Select(p => Path.GetFullPath(p).TrimEnd('/', '\\')).FirstOrDefault(p => path.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    internal static bool CanWrite(string folder)
    {
        try { var test = Path.Combine(folder, ".kinora-" + Guid.NewGuid().ToString("N")); File.WriteAllBytes(test, []); File.Delete(test); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
