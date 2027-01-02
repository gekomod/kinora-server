using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KINORA.Server;
using Microsoft.Data.Sqlite;

sealed record ConvertRequest(long MediaId);
sealed record ConvertSettings(bool Trash);

/// <summary>
/// Makes a 1080p copy of a 4K film once, so that nobody has to wait for it while watching. One film at a time, with low priority.
/// The original is touched only after the whole new file has been read back.
/// </summary>
sealed class Converter(string connectionString, Database db, EventLogStore events, JellyfinCatalog catalog, Transcoder transcoder, ScanCoordinator scans, Trash trash, IntroStore intros, ILogger<Converter> logger) : BackgroundService
{
    /// <summary>Status: queued, running, checking, ready (waits for a good moment to take its place), done, failed. Flawed: FFmpeg complained about the original.</summary>
    sealed record Job(long Id, long MediaId, string Title, string Source, long Size, string Modified, bool Trash, string Status, bool Flawed, string? Note);

    readonly SemaphoreSlim _gate = new(1, 1);
    sealed record Running(long Id, CancellationTokenSource Cancel);
    volatile Running? _running;
    volatile bool _paused;
    double _percent;

    async Task<SqliteConnection> OpenAsync() { var c = new SqliteConnection(connectionString); await c.OpenAsync(); return c; }
    async Task<int> RunAsync(string sql, params (string Name, object? Value)[] values)
    {
        await using var c = await OpenAsync();
        await using var x = c.CreateCommand();
        x.CommandText = sql;
        foreach (var (name, value) in values) x.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await x.ExecuteNonQueryAsync();
    }

    public Task InitializeAsync() => RunAsync("""
        CREATE TABLE IF NOT EXISTS conversions(id INTEGER PRIMARY KEY AUTOINCREMENT,media_id INTEGER NOT NULL,title TEXT NOT NULL,source TEXT NOT NULL,size_bytes INTEGER NOT NULL,modified_utc TEXT NOT NULL,
          trash INTEGER NOT NULL,status TEXT NOT NULL DEFAULT 'queued',flawed INTEGER NOT NULL DEFAULT 0,note TEXT);
        UPDATE conversions SET status='queued' WHERE status IN('running','checking');
        """);

    async Task<List<Job>> JobsAsync()
    {
        var list = new List<Job>();
        await using var c = await OpenAsync();
        await using var x = c.CreateCommand();
        x.CommandText = "SELECT id,media_id,title,source,size_bytes,modified_utc,trash,status,flawed,note FROM conversions ORDER BY id";
        await using var r = await x.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5), r.GetInt32(6) == 1, r.GetString(7), r.GetInt32(8) == 1, r.IsDBNull(9) ? null : r.GetString(9)));
        return list;
    }
    Task SetAsync(Job job, string status, string? note = null, bool flawed = false) => RunAsync("UPDATE conversions SET status=$s,note=$n,flawed=$f WHERE id=$i", ("$s", status), ("$n", note), ("$f", flawed ? 1 : 0), ("$i", job.Id));
    async Task FailAsync(Job job, string reason)
    {
        Discard(job);
        await SetAsync(job, "failed", reason);
        await events.WriteAsync("error", "library", "Nie udało się przerobić filmu na 1080p", $"{job.Title}: {reason} Oryginał został bez zmian.");
    }

    static string Part(Job job) => Path.Combine(Path.GetDirectoryName(job.Source)!, $".kinora-{job.Id}.part");
    void Discard(Job job) { try { File.Delete(Part(job)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogWarning(e, "Został niedokończony plik"); } }

    static ProbeStream? VideoOf(Entry e) => e.Probe?.Streams.FirstOrDefault(s => s.Type == "Video");
    static bool Is4K(Entry e) => VideoOf(e) is { } v && (v.Width > 2000 || v.Height > 1100);
    async Task<bool> TrashOnAsync() => await db.GetSettingAsync("convert_trash") == "1";

    public async Task<object> ListAsync(int page)
    {
        var all = await catalog.GetAsync();
        var films = MediaAdmin.Entries(all).Where(Is4K).OrderByDescending(e => e.Row.Size).ToList();
        var smaller = MediaAdmin.Groups(all).Where(g => g.Any(e => VideoOf(e) != null && !Is4K(e))).SelectMany(g => g).Select(e => e.Row.Id).ToHashSet();
        var jobs = await JobsAsync();
        var busy = jobs.Where(j => j.Status is not ("done" or "failed")).Select(j => j.MediaId).ToHashSet();
        const int size = 30;
        var pages = Math.Max(1, (films.Count + size - 1) / size);
        page = Math.Clamp(page, 1, pages);
        return new
        {
            ffmpeg = (await CodecReport.Tools.GetAsync()).Available, trash = await TrashOnAsync(), trashDays = Math.Max(1, await trash.DaysAsync()), page, totalPages = pages, total = films.Count, totalBytes = films.Sum(e => e.Row.Size),
            jobs = jobs.Select(j => new { j.Id, j.Title, j.Status, j.Note, j.Trash, percent = _running?.Id == j.Id ? Math.Round(_percent) : 0, paused = _running?.Id == j.Id && _paused }),
            items = films.Skip((page - 1) * size).Take(size).Select(e => new { title = MediaAdmin.Name(e), poster = e.Row.Poster, file = MediaAdmin.FileInfoOf(e), smaller = smaller.Contains(e.Row.Id), busy = busy.Contains(e.Row.Id) })
        };
    }

    /// <summary>Null when the film is in the queue, otherwise why it cannot be.</summary>
    public async Task<string?> AddAsync(long media)
    {
        catalog.Invalidate();
        var all = await catalog.GetAsync();
        if (MediaAdmin.Entries(all).FirstOrDefault(e => e.Row.Id == media) is not { } entry) return "Tego filmu nie ma już w bibliotece.";
        if (!Is4K(entry)) return "Ten film nie jest w 4K.";
        if (!(await CodecReport.Tools.GetAsync()).Available) return "Na serwerze nie ma FFmpeg.";
        var file = new FileInfo(entry.Row.Path);
        if (!file.Exists) return "Nie widać tego pliku na dysku. Sprawdź, czy dysk jest podłączony.";
        if (!MediaAdmin.CanWrite(file.DirectoryName!)) return "Serwer nie ma prawa zapisu w tym folderze. W Dockerze usuń „:ro” przy tym folderze w docker-compose.yml i sprawdź uprawnienia użytkownika kontenera.";
        if (File.Exists(Target(file.FullName))) return "Obok jest już plik „" + Path.GetFileName(Target(file.FullName)) + "”.";
        await RunAsync("DELETE FROM conversions WHERE media_id=$m AND status IN('done','failed')", ("$m", media));
        var added = await RunAsync("INSERT INTO conversions(media_id,title,source,size_bytes,modified_utc,trash) SELECT $m,$t,$p,$s,$d,$k WHERE NOT EXISTS(SELECT 1 FROM conversions WHERE media_id=$m)",
            ("$m", media), ("$t", MediaAdmin.Name(entry)), ("$p", file.FullName), ("$s", file.Length), ("$d", file.LastWriteTimeUtc.ToString("O")), ("$k", await TrashOnAsync() ? 1 : 0));
        return added > 0 ? null : "Ten film jest już w kolejce.";
    }

    public Task SaveAsync(ConvertSettings s) => db.SetSettingAsync("convert_trash", s.Trash ? "1" : "0");

    /// <summary>Takes the film off the list; work in progress stops.</summary>
    public async Task<bool> RemoveAsync(long id)
    {
        await _gate.WaitAsync();
        try
        {
            if ((await JobsAsync()).FirstOrDefault(j => j.Id == id) is not { } job) return false;
            await RunAsync("DELETE FROM conversions WHERE id=$i", ("$i", id));
            if (_running is { } now && now.Id == id) now.Cancel.Cancel(); // the worker removes the unfinished file
            else Discard(job);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>"Film.2160p.HDR.x265.mkv" becomes "Film.1080p.x264.mkv", "Film.mkv" becomes "Film.1080p.mkv".</summary>
    internal static string Target(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        const string size = @"(?i)(?<![a-z0-9])(?:2160p|4k|uhd)(?![a-z0-9])";
        var mark = Regex.Match(name, size);
        if (mark.Success)
        {
            var rest = Regex.Replace(name[(mark.Index + mark.Length)..], size + @"|(?<![a-z0-9])(?:hdr10\+|hdr10plus|hdr10|hdr|hlg|dovi|dv|dolby[ ._-]?vision|10[ ._-]?bit)(?![a-z0-9])", "", RegexOptions.IgnoreCase);
            rest = Regex.Replace(rest, @"(?<![a-z0-9])(?:x265|h[ .]?265|hevc)(?![a-z0-9])", "x264", RegexOptions.IgnoreCase);
            rest = Regex.Replace(Regex.Replace(rest, @"\[[ ._-]*\]|\([ ._-]*\)", ""), @"([ ._])[ ._]+", "$1").TrimEnd(' ', '.', '_', '-');
            name = name[..mark.Index] + "1080p" + rest;
        }
        else name += ".1080p";
        return Path.Combine(Path.GetDirectoryName(path)!, name + ".mkv");
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stop);
                try
                {
                    var jobs = await JobsAsync();
                    foreach (var job in jobs.Where(j => j.Status == "ready")) await FinishAsync(job);
                    if (jobs.FirstOrDefault(j => j.Status == "queued") is { } next) await WorkAsync(next, stop);
                }
                catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Przerabianie filmów nie powiodło się"); await Task.Delay(TimeSpan.FromSeconds(30), stop); }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task WorkAsync(Job job, CancellationToken stop)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        await _gate.WaitAsync(stop);
        try
        {
            if ((await JobsAsync()).All(j => j.Id != job.Id)) return;
            _percent = 0; _paused = false; _running = new(job.Id, cancel);
            await SetAsync(job, "running");
        }
        finally { _gate.Release(); }
        try
        {
            var (reason, flawed) = await EncodeAsync(job, cancel.Token);
            if (reason != null) await FailAsync(job, reason);
            else await SetAsync(job, "ready", null, flawed);
        }
        catch (OperationCanceledException) { Discard(job); if (stop.IsCancellationRequested) throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException) { await FailAsync(job, e.Message); }
        finally { _running = null; _paused = false; }
    }

    async Task<(string? Reason, bool Flawed)> EncodeAsync(Job job, CancellationToken cancel)
    {
        if (!Unchanged(job)) return ("Plik zmienił się albo zniknął.", false);
        var probe = await FileDetails.ReadAsync(job.Source, cancel);
        if (probe.Duration <= 0 || probe.Streams.FirstOrDefault(s => s.Type == "Video") is not { } video) return ("Pliku nie da się odczytać.", false);
        var (color, end) = await InspectAsync(job.Source, video.Index, probe.Duration, cancel);
        if (color == null) return ("To Dolby Vision bez zwykłej warstwy obrazu. Kolory wyszłyby fałszywe.", false);
        if (end == null) return ("Nie da się sprawdzić, gdzie film się kończy.", false);
        video = video with { Range = color };

        var folder = Path.GetDirectoryName(job.Source)!;
        var needed = Math.Min(job.Size, (long)(probe.Duration * 3_500_000)); // 20 Mb/s of picture and the original sound
        if (new DriveInfo(folder).AvailableFreeSpace < needed) return ($"Za mało miejsca na dysku. Potrzeba do {needed / 1_000_000_000.0:0.#} GB.", false);

        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 16).ToString();
        List<string> a = ["-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-progress", "pipe:1", "-y", "-threads", threads, "-filter_threads", threads, "-i", job.Source, "-map", "0:" + video.Index, "-map", "0:a?", "-map", "0:s?", "-map", "0:t?",
            "-vf", Transcoder.Filters(video, 1920, 1080), "-c", "copy", "-c:v", "libx264", "-threads", threads, "-preset", "medium", "-crf", "18", "-maxrate", "20M", "-bufsize", "40M", "-profile:v", "high"];
        var subtitles = probe.Streams.Where(s => s.Type == "Subtitle").ToList();
        for (var n = 0; n < subtitles.Count; n++) if (subtitles[n].Codec == "mov_text") a.AddRange(["-c:s:" + n, "srt"]); // MP4 text has no place in MKV
        a.AddRange(["-max_muxing_queue_size", "4096", "-f", "matroska", Part(job)]);
        var made = await FfmpegAsync(a, probe.Duration, 0, 90, cancel);
        if (made.Code != 0) return (Short(made.Errors), false);

        await SetAsync(job, "checking");
        var copy = await FileDetails.ReadAsync(Part(job), cancel);
        int Count(ProbeData p, string type) => p.Streams.Count(s => s.Type == type);
        if (copy.Streams.FirstOrDefault(s => s.Type == "Video") is not { Codec: "h264", Width: <= 1920, Height: <= 1080 } || Count(copy, "Audio") != Count(probe, "Audio") || Count(copy, "Subtitle") != subtitles.Count) return ("W nowym pliku brakuje obrazu, dźwięku lub napisów.", false);
        var read = await FfmpegAsync(["-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-progress", "pipe:1", "-threads", threads, "-i", Part(job), "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "null", "-"], probe.Duration, 90, 100, cancel);
        if (read.Code != 0 || read.Errors.Length > 0) return ("Nowy plik jest uszkodzony: " + Short(read.Errors), false);
        if (read.Seconds < end - 2) return ($"Nowy film jest za krótki: {read.Seconds:0} s zamiast {end:0} s.", false);
        return (null, made.Errors.Length > 0);
    }

    static bool Unchanged(Job job) => new FileInfo(job.Source) is { Exists: true } f && f.Length == job.Size && f.LastWriteTimeUtc.ToString("O") == job.Modified;
    static string Short(string text) => text.Length == 0 ? "FFmpeg przerwał pracę." : text.Length > 300 ? "…" + text[^300..] : text;

    /// <summary>Kind of colours (null: cannot be shown properly) and the time of the last frame. The length of a file is no good for that: sound or subtitles may be longer.</summary>
    static async Task<(string? Color, double? End)> InspectAsync(string path, int index, double duration, CancellationToken cancel)
    {
        var (_, text, _) = await LowPriority.RunAsync("ffprobe", ["-v", "error", "-select_streams", index.ToString(), "-show_streams", "-show_format", "-of", "json", path], TimeSpan.FromMinutes(1), cancel);
        using var doc = JsonDocument.Parse(text);
        var stream = doc.RootElement.GetProperty("streams")[0];
        var color = stream.TryGetProperty("color_transfer", out var t) ? t.GetString() switch { "smpte2084" => "HDR10", "arib-std-b67" => "HLG", _ => "SDR" } : "SDR";
        if (stream.TryGetProperty("side_data_list", out var list) && list.EnumerateArray().Any(d => d.TryGetProperty("dv_profile", out _) && !(d.TryGetProperty("dv_bl_signal_compatibility_id", out var base_) && base_.GetInt32() > 0))) color = null;
        static double? Seconds(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        var start = doc.RootElement.GetProperty("format").TryGetProperty("start_time", out var st) ? Seconds(st.GetString()) ?? 0 : 0;
        foreach (var back in (int[])[60, 600])
        {
            var from = Math.Max(0, start + duration - back).ToString("0.###", CultureInfo.InvariantCulture);
            var (_, times, _) = await LowPriority.RunAsync("ffprobe", ["-v", "error", "-select_streams", index.ToString(), "-read_intervals", from + "%", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], TimeSpan.FromMinutes(5), cancel);
            if (times.Split('\n').Select(l => Seconds(l.Trim().TrimEnd(','))).Max() is { } last) return (color, last - start);
        }
        return (color, null);
    }

    async Task<(int Code, string Errors, double Seconds)> FfmpegAsync(List<string> args, double duration, double from, double to, CancellationToken cancel)
    {
        using var process = LowPriority.Start("ffmpeg", args);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        // Somebody is watching: their film needs the disk, and the processor when it is made at this very moment.
        var pausing = Task.Run(async () =>
        {
            try { while (true) { if ((transcoder.Busy || Watching.Now) != _paused && Transcoder.Pause(process, !_paused)) _paused = !_paused; await Task.Delay(1000, ended.Token); } }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
        double seconds = 0;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancel) is { } line)
                if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var time)) { seconds = time / 1e6; _percent = from + (to - from) * Math.Clamp(seconds / duration, 0, 1); }
            await process.WaitForExitAsync(cancel);
            return (process.ExitCode, (await errors).Trim(), seconds);
        }
        finally
        {
            try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); } } catch { /* already finished */ }
            ended.Cancel(); await pausing; _paused = false;
        }
    }

    /// <summary>Puts the new file in the library, in place of the original when asked. Comes back later when the moment is bad.</summary>
    async Task FinishAsync(Job job)
    {
        await _gate.WaitAsync();
        try
        {
            if ((await JobsAsync()).All(j => j.Id != job.Id)) return;
            catalog.Invalidate();
            var entry = MediaAdmin.Entries(await catalog.GetAsync()).FirstOrDefault(e => e.Row.Id == job.MediaId && e.Row.Path == job.Source);
            if (entry == null || !Unchanged(job)) { await FailAsync(job, "Plik zmienił się albo zniknął."); return; }
            if (!File.Exists(Part(job))) { await FailAsync(job, "Nowy plik zniknął."); return; }
            if (scans.ActiveJobs.Any(s => s.LibraryId == entry.Row.LibraryId)) return; // a scan under way would not know the new file
            var replace = job.Trash && !job.Flawed;
            if (replace && await WatchedAsync(job.MediaId)) { await SetAsync(job, "ready", "Czeka, aż ktoś skończy oglądać ten film."); return; }
            var target = Target(job.Source);
            if (File.Exists(target)) { await FailAsync(job, "Obok jest już plik „" + Path.GetFileName(target) + "”."); return; }

            try
            {
                // The date of the original keeps the film out of "recently added".
                try { File.SetLastWriteTimeUtc(Part(job), File.GetLastWriteTimeUtc(job.Source)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                var probe = await FileDetails.ReadAsync(Part(job));
                File.Move(Part(job), target);
                var extra = MediaAdmin.Companions(job.Source);
                CopyBeside(job.Source, target, extra);
                var fresh = await RegisterAsync(job, target);
                await catalog.SaveProbeAsync(fresh, probe);
                foreach (var credits in new[] { false, true })
                    foreach (var (plugin, start, finish) in await intros.GetAsync(job.MediaId, job.Size, credits)) await intros.SetAsync(plugin, fresh, new FileInfo(target).Length, TimeSpan.FromTicks(start), TimeSpan.FromTicks(finish), credits);

                var note = job.Trash && job.Flawed ? "FFmpeg znalazł błędy w pliku 4K, dlatego 4K zostało. Obejrzyj nowy plik, zanim usuniesz stary." : null;
                if (replace)
                    try
                    {
                        var root = MediaAdmin.RootOf(await db.GetPathsAsync(entry.Row.LibraryId), job.Source) ?? throw new IOException("plik leży poza folderami biblioteki");
                        await trash.PutAsync(job.MediaId, job.Title, root, job.Source, extra, job.Size, fresh);
                        note = "Wersja 4K jest w koszu.";
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { note = "Nie udało się przenieść 4K do kosza: " + e.Message; }
                catalog.Invalidate();
                await SetAsync(job, "done", note);
                await events.WriteAsync("information", "library", "Przerobiono film na 1080p", $"{job.Title}: {target}{(note == null ? "" : ". " + note)}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await FailAsync(job, e.Message); }
        }
        finally { _gate.Release(); }
    }

    async Task<bool> WatchedAsync(long media)
    {
        await using var c = await OpenAsync();
        await using var x = c.CreateCommand();
        x.CommandText = "SELECT EXISTS(SELECT 1 FROM playback_sessions WHERE media_id=$i AND ended_utc IS NULL AND last_seen_utc>$n)";
        x.Parameters.AddWithValue("$i", media); x.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"));
        return Convert.ToInt64(await x.ExecuteScalarAsync()) == 1;
    }

    /// <summary>Subtitles and descriptions belong to a film by its name, so the new name needs its own.</summary>
    static void CopyBeside(string from, string to, List<string> beside)
    {
        int length = Path.GetFileNameWithoutExtension(from).Length;
        string Renamed(string file, string folder) => Path.Combine(folder, Path.GetFileNameWithoutExtension(to) + Path.GetFileName(file)[length..]);
        var all = beside.Select(f => (From: f, To: Renamed(f, Path.GetDirectoryName(to)!))).ToList();
        if (PlaybackFiles.DownloadedFolder(from) is { } old && PlaybackFiles.DownloadedFolder(to) is { } folder && Directory.Exists(old))
        {
            Directory.CreateDirectory(folder);
            all.AddRange(Directory.GetFiles(old).Where(f => Path.GetFileName(f).Length > length).Select(f => (f, Renamed(f, folder))));
        }
        foreach (var (source, copy) in all) if (!File.Exists(copy)) File.Copy(source, copy);
    }

    /// <summary>The new file starts with everything known about the original, also what was corrected by hand.</summary>
    async Task<long> RegisterAsync(Job job, string path)
    {
        const string known = "library_id,title,kind,created_at,year,overview,poster,backdrop,tmdb_id,rating,duration,genres,\"cast\",original_title,source_title,source_year,audio_languages,subtitle_languages,media_type,series_title,season_number,episode_number,episode_name,is_special,imdb_id,imdb_rating,imdb_votes,edited,external_subs";
        var file = new FileInfo(path);
        await RunAsync($"""
            INSERT OR IGNORE INTO media({known},path,extension,size_bytes,modified_utc,release_flags) SELECT {known},$p,'.mkv',$s,$m,$f FROM media WHERE id=$i;
            INSERT OR IGNORE INTO playback_progress(media_id,position_seconds,duration_seconds,updated_utc) SELECT (SELECT id FROM media WHERE path=$p),position_seconds,duration_seconds,updated_utc FROM playback_progress WHERE media_id=$i;
            """, ("$p", path), ("$s", file.Length), ("$m", file.LastWriteTimeUtc.ToString("O")), ("$f", MediaProbe.GetReleaseFlags(Path.GetFileNameWithoutExtension(path))), ("$i", job.MediaId));
        return await db.FindIdByPathAsync(path);
    }
}

static class ConverterAdmin
{
    public static void MapConverterAdmin(this WebApplication app)
    {
        const string root = "/api/v1/admin/conversions";
        app.MapGet(root, async (int? page, Converter converter) => Results.Ok(await converter.ListAsync(page ?? 1)));
        app.MapPost(root, async (ConvertRequest r, Converter converter) => await converter.AddAsync(r.MediaId) is { } error ? Results.Conflict(new { error }) : Results.Ok(new { status = "queued" }));
        app.MapPut(root + "/settings", async (ConvertSettings r, Converter converter) => { await converter.SaveAsync(r); return Results.Ok(new { status = "saved" }); });
        app.MapDelete(root + "/{id:long}", async (long id, Converter converter) => await converter.RemoveAsync(id) ? Results.Ok(new { status = "removed" }) : Results.NotFound(new { error = "Tego filmu nie ma już na liście." }));
    }
}
