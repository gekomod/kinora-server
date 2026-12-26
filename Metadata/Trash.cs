using System.Text.Json;
using KINORA.Server;
using Microsoft.Data.Sqlite;

sealed record MovedFile(string From, string To);
sealed record TrashItem(long Id, long MediaId, string Title, string Root, string Folder, List<MovedFile> Files, long Size, DateTime Deleted);
sealed record TrashSettings(int Days);

/// <summary>Deleted films wait in a hidden folder of their own library, on the same disk, so moving them there takes no time and no space.</summary>
sealed class Trash(string connectionString, Database db, EventLogStore events, JellyfinCatalog catalog, TrickplayService trickplay, ILogger<Trash> logger) : BackgroundService
{
    public const string FolderName = ".kinora-kosz";
    readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<int> DaysAsync() => int.TryParse(await db.GetSettingAsync("trash_days"), out var days) ? Math.Clamp(days, 0, 90) : 7;

    async Task<SqliteConnection> OpenAsync() { var c = new SqliteConnection(connectionString); await c.OpenAsync(); return c; }
    static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var x = c.CreateCommand(); x.Transaction = tx; x.CommandText = sql;
        foreach (var (name, value) in values) x.Parameters.AddWithValue(name, value);
        return x;
    }

    public async Task<List<TrashItem>> ListAsync()
    {
        var list = new List<TrashItem>();
        await using var c = await OpenAsync();
        await using var r = await Command(c, null, "SELECT id,media_id,title,root,folder,files,size,deleted_utc FROM trash ORDER BY id DESC").ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), JsonSerializer.Deserialize<List<MovedFile>>(r.GetString(5)) ?? [], r.GetInt64(6), DateTime.Parse(r.GetString(7), null, System.Globalization.DateTimeStyles.RoundtripKind)));
        return list;
    }

    /// <summary>Moves the film and its companions. Throws when the film itself cannot be moved; nothing has changed then. Returns the companions that stayed.</summary>
    public async Task<List<string>> PutAsync(long media, string title, string root, string video, List<string> extra, long size, long? heir)
    {
        await _gate.WaitAsync();
        try
        {
            var folder = Path.Combine(root, FolderName, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{media}");
            Directory.CreateDirectory(folder);
            var ignore = Path.Combine(root, FolderName, ".ignore"); // Jellyfin and Emby skip a folder with this file
            if (!File.Exists(ignore)) await File.WriteAllTextAsync(ignore, "");
            var moved = new List<MovedFile>();
            var left = new List<string>();
            void Move(string from) { var to = Path.Combine(folder, Path.GetFileName(from)); File.Move(from, to); moved.Add(new(from, to)); }
            try { Move(video); }
            catch { try { Directory.Delete(folder); } catch (IOException) { } throw; }
            foreach (var file in extra)
                try { Move(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add(file); }
            try
            {
                await using var c = await OpenAsync();
                await using var tx = c.BeginTransaction();
                // The row stays with everything it knows and only stops being a film, so restoring brings it all back.
                await Command(c, tx, "UPDATE media SET kind='trash' WHERE id=$i;INSERT INTO trash(media_id,title,root,folder,files,size,deleted_utc)VALUES($i,$t,$r,$f,$l,$s,$d)",
                    ("$i", media), ("$t", title), ("$r", root), ("$f", folder), ("$l", JsonSerializer.Serialize(moved)), ("$s", size), ("$d", DateTime.UtcNow.ToString("O"))).ExecuteNonQueryAsync();
                if (heir is { } other)
                    await Command(c, tx, "INSERT OR IGNORE INTO app_user_data(user_id,item_key,favorite,played,position_ticks,last_played_utc) SELECT user_id,$h,favorite,played,position_ticks,last_played_utc FROM app_user_data WHERE item_key=$k", ("$h", "m:" + other), ("$k", "m:" + media)).ExecuteNonQueryAsync();
                await tx.CommitAsync();
            }
            catch { foreach (var m in moved) File.Move(m.To, m.From); throw; }
            RemoveEmpty(Path.GetDirectoryName(video)!, root);
            return left;
        }
        finally { _gate.Release(); }
    }

    public static void RemoveEmpty(string folder, string root)
    {
        try { if (folder != root && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Null when done, otherwise what is in the way.</summary>
    public async Task<string?> RestoreAsync(long id)
    {
        await _gate.WaitAsync();
        try
        {
            if ((await ListAsync()).FirstOrDefault(t => t.Id == id) is not { } item) return "Tego filmu nie ma już w koszu.";
            var here = item.Files.Where(f => File.Exists(f.To)).ToList();
            if (here.Count == 0 || here[0] != item.Files[0]) return "Nie widać tego pliku w koszu. Sprawdź, czy dysk jest podłączony.";
            if (here.FirstOrDefault(f => File.Exists(f.From)) is { } taken) return "W tym miejscu jest już inny plik: " + taken.From;
            var back = new List<MovedFile>();
            try { foreach (var f in here) { Directory.CreateDirectory(Path.GetDirectoryName(f.From)!); File.Move(f.To, f.From); back.Add(f); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                foreach (var f in back) try { File.Move(f.From, f.To); } catch (IOException) { }
                return "Nie udało się przenieść pliku. Serwer nie ma prawa zapisu w tym folderze.";
            }
            await using (var c = await OpenAsync())
                await Command(c, null, "UPDATE media SET kind='video' WHERE id=$m AND kind='trash';DELETE FROM trash WHERE id=$i", ("$m", item.MediaId), ("$i", id)).ExecuteNonQueryAsync();
            Clean(item);
            catalog.Invalidate();
            await events.WriteAsync("information", "library", "Przywrócono film z kosza", item.Files[0].From);
            return null;
        }
        finally { _gate.Release(); }
    }

    static void Clean(TrashItem item)
    {
        var bin = Path.Combine(item.Root, FolderName);
        if (Path.GetDirectoryName(item.Folder) != bin) return;
        try
        {
            if (Directory.Exists(item.Folder)) Directory.Delete(item.Folder, true);
            if (Directory.Exists(bin) && Directory.EnumerateFileSystemEntries(bin).All(f => Path.GetFileName(f) == ".ignore")) Directory.Delete(bin, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async Task<bool> EraseAsync(long id)
    {
        await _gate.WaitAsync();
        try
        {
            if ((await ListAsync()).FirstOrDefault(t => t.Id == id) is not { } item) return false;
            var gone = false;
            if (!Directory.Exists(item.Folder))
            {
                // Emptied by hand, or the disk is not there now. Only the first one may be forgotten.
                try { if (!Directory.Exists(item.Root) || !Directory.EnumerateFileSystemEntries(item.Root).Any()) return false; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            }
            Clean(item);
            if (Directory.Exists(item.Folder)) return false;
            await using (var c = await OpenAsync())
            await using (var tx = c.BeginTransaction())
            {
                await using var row = Command(c, tx, "SELECT 1 FROM media WHERE id=$i AND kind='trash'", ("$i", item.MediaId));
                gone = await row.ExecuteScalarAsync() != null; // false when a new file has taken this place in the library
                if (gone) await Command(c, tx, ForgetSql, ("$i", item.MediaId), ("$k", "m:" + item.MediaId)).ExecuteNonQueryAsync();
                await Command(c, tx, "DELETE FROM trash WHERE id=$i", ("$i", id)).ExecuteNonQueryAsync();
                await tx.CommitAsync();
            }
            if (gone) { trickplay.DeleteCache(item.MediaId); PlaybackFiles.ForgetDownloaded(item.Files[0].From); }
            await events.WriteAsync("warning", "library", "Usunięto film z dysku", $"{item.Title}: {item.Files[0].From}");
            return true;
        }
        finally { _gate.Release(); }
    }

    public const string ForgetSql = "DELETE FROM app_user_data WHERE item_key=$k;DELETE FROM watch_history WHERE media_id=$i;DELETE FROM playback_sessions WHERE media_id=$i;DELETE FROM playback_progress WHERE media_id=$i;DELETE FROM media_probe WHERE media_id=$i;DELETE FROM media WHERE id=$i";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stop);
            while (true)
            {
                try
                {
                    var before = DateTime.UtcNow.AddDays(-Math.Max(1, await DaysAsync()));
                    foreach (var item in (await ListAsync()).Where(t => t.Deleted < before)) await EraseAsync(item.Id);
                }
                catch (Exception e) when (e is SqliteException or IOException) { logger.LogWarning(e, "Kosz nie został opróżniony"); }
                await Task.Delay(TimeSpan.FromHours(1), stop);
            }
        }
        catch (OperationCanceledException) { }
    }
}

static class TrashAdmin
{
    public static void MapTrashAdmin(this WebApplication app, Database db)
    {
        app.MapGet("/api/v1/admin/media/trash", async (Trash trash) =>
        {
            var days = await trash.DaysAsync();
            var items = await trash.ListAsync();
            return Results.Ok(new { days, totalBytes = items.Sum(t => t.Size), items = items.Select(t => new { t.Id, t.Title, path = t.Files[0].From, sizeBytes = t.Size, deletedUtc = t.Deleted, eraseUtc = t.Deleted.AddDays(Math.Max(1, days)) }) });
        });
        app.MapPost("/api/v1/admin/media/trash/settings", async (TrashSettings r) =>
        {
            if (r.Days is < 0 or > 90) return Results.BadRequest(new { error = "Podaj od 0 do 90 dni." });
            await db.SetSettingAsync("trash_days", r.Days.ToString());
            return Results.Ok(new { status = "saved" });
        });
        app.MapPost("/api/v1/admin/media/trash/{id:long}/restore", async (long id, Trash trash) => await trash.RestoreAsync(id) is { } error ? Results.Conflict(new { error }) : Results.Ok(new { status = "restored" }));
        app.MapDelete("/api/v1/admin/media/trash/{id:long}", async (long id, Trash trash) => await trash.EraseAsync(id) ? Results.Ok(new { status = "erased" }) : Results.Conflict(new { error = "Nie udało się usunąć plików. Sprawdź, czy dysk jest podłączony i czy serwer ma prawo zapisu." }));
    }
}
