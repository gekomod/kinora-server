using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KINORA.Server;

/// <summary>Background generation of 10-second seek previews in 10x10 JPEG sprite sheets.</summary>
public sealed class TrickplayService : IDisposable
{
    // One film at a time, the rest wait as "queued"; a few places of that film are read at once.
    private readonly SemaphoreSlim _slots = new(1, 1);
    private readonly ConcurrentDictionary<Process, byte> _running = new();
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(30);
    private const string Fit = "scale=160:90:force_original_aspect_ratio=decrease:out_range=pc,pad=160:90:(ow-iw)/2:(oh-ih)/2";
    public const int MaxParallel = 16;
    /// <summary>How many places of a film are read at once; 0 picks it from the number of processor threads.</summary>
    public int Parallelism { get; set; }
    private int Workers => Parallelism > 0 ? Math.Min(Parallelism, MaxParallel) : Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
    private readonly string _root;
    private readonly ConcurrentDictionary<long, TrickplayJob> _jobs = new();
    public TrickplayService(string dataDir) { _root = Path.Combine(dataDir, "trickplay"); Directory.CreateDirectory(_root); }
    // Returns a stable state instead of making an idempotent request look like an HTTP conflict.
    public string Start(long id, string mediaPath)
    {
        var dir = DirectoryFor(id);
        if (File.Exists(Path.Combine(dir, "index.vtt"))) return "ready";
        if (_jobs.TryGetValue(id, out var previous))
        {
            if (previous.Status is "queued" or "probing" or "indexing") return previous.Status;
            if (previous.Status == "ready") return "ready";
            if (previous.Status == "failed") _jobs.TryRemove(id, out _);
        }
        var job = new TrickplayJob(id, "queued", 0, null, DateTimeOffset.UtcNow);
        if (!_jobs.TryAdd(id, job))
            return _jobs.TryGetValue(id, out var current) ? current.Status : "queued";
        _ = Task.Run(() => GenerateAsync(id, mediaPath));
        return "queued";
    }
    public object GetStatus(long id)
    {
        if (_jobs.TryGetValue(id, out var job)) return job;
        var vtt = GetVttPath(id);
        return new { mediaId = id, status = File.Exists(vtt) ? "ready" : "not_generated", progress = File.Exists(vtt) ? 100 : 0, error = (string?)null };
    }
    public string GetVttPath(long id) => Path.Combine(DirectoryFor(id), "index.vtt");
    public string GetSpritePath(long id, string sprite)
    {
        var dir = DirectoryFor(id);
        // Sheets made by older versions were numbered from 001, while index.vtt counts from 000.
        if (!File.Exists(Path.Combine(dir, "000.jpg")) && int.TryParse(sprite, out var n)) sprite = (n + 1).ToString("000", CultureInfo.InvariantCulture);
        return Path.Combine(dir, sprite + ".jpg");
    }
    public object GetAdminSummary()
    {
        var dirs = Directory.Exists(_root) ? Directory.GetDirectories(_root) : Array.Empty<string>();
        long bytes = 0; var ready = 0; var failed = 0; var running = 0; var queued = 0;
        var items = new List<object>();
        foreach (var dir in dirs)
        {
            if (!long.TryParse(Path.GetFileName(dir), out var id)) continue;
            var files = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
            var size = files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            bytes += size;
            var status = GetStatus(id);
            var state = status.GetType().GetProperty("Status")?.GetValue(status)?.ToString()
                ?? status.GetType().GetProperty("status")?.GetValue(status)?.ToString() ?? "not_generated";
            if (state == "ready") ready++; else if (state == "failed") failed++; else if (state is "queued" or "probing" or "indexing") { running++; if (state == "queued") queued++; }
            var detail = _jobs.TryGetValue(id, out var currentJob) ? currentJob : null;
            items.Add(new { mediaId = id, status = state, progress = detail?.Progress ?? (state == "ready" ? 100 : 0), error = detail?.Error, sizeBytes = size, spriteCount = files.Count(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)), updatedUtc = detail?.UpdatedUtc ?? Directory.GetLastWriteTimeUtc(dir) });
        }
        return new { parallel = Parallelism, workers = Workers, total = dirs.Length, ready, failed, running, queued, cacheBytes = bytes, items = items.ToArray() };
    }
    public bool DeleteCache(long id)
    {
        if (id <= 0) return false;
        if (_jobs.TryGetValue(id, out var job) && job.Status is "queued" or "probing" or "indexing") return false;
        var dir = Path.Combine(_root, id.ToString(CultureInfo.InvariantCulture));
        if (!Directory.Exists(dir)) return false;
        Directory.Delete(dir, true); _jobs.TryRemove(id, out _); return true;
    }
    public void Dispose() { foreach (var p in _running.Keys) try { p.Kill(true); } catch { /* already finished */ } }
    private string DirectoryFor(long id) { var d = Path.Combine(_root, id.ToString(CultureInfo.InvariantCulture)); Directory.CreateDirectory(d); return d; }

    private async Task GenerateAsync(long id, string mediaPath)
    {
        var dir = DirectoryFor(id);
        await _slots.WaitAsync();
        try
        {
            await Watching.QuietAsync();
            Update(id, "probing", 2, null);
            var duration = await ProbeDurationAsync(mediaPath);
            if (duration <= 0) throw new InvalidOperationException("Nie udało się odczytać długości pliku przez ffprobe.");
            foreach (var old in Directory.GetFiles(dir, "*.jpg")) File.Delete(old);
            if (!await JumpAsync(id, mediaPath, dir, duration)) await ReadWholeAsync(mediaPath, dir);
            var sprites = Directory.GetFiles(dir, "*.jpg").OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (sprites.Length == 0) throw new InvalidOperationException("FFmpeg nie wygenerował arkuszy miniaturek.");
            Update(id, "indexing", 90, null);
            await WriteVttAsync(GetVttPath(id), duration, sprites.Length);
            var info = new { mediaId = id, durationSeconds = duration, intervalSeconds = 10, thumbnailWidth = 160, thumbnailHeight = 90, columns = 10, rows = 10, spriteCount = sprites.Length, vtt = $"/api/v1/media/{id}/trickplay/index.vtt" };
            await File.WriteAllTextAsync(Path.Combine(dir, "info.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
            Update(id, "ready", 100, null);
        }
        catch (Exception ex) { Update(id, "failed", 0, ex.Message); }
        finally { _slots.Release(); }
    }
    // Jumps from key frame to key frame, so only a small part of the file is read. False: the file cannot be searched this way.
    private async Task<bool> JumpAsync(long id, string mediaPath, string dir, double duration)
    {
        var frames = Path.Combine(dir, "frames");
        if (Directory.Exists(frames)) Directory.Delete(frames, true);
        Directory.CreateDirectory(frames);
        try
        {
            var count = (int)Math.Ceiling(duration / 10.0); var done = 0; var seen = 0;
            string Frame(int i) => Path.Combine(frames, i.ToString("00000", CultureInfo.InvariantCulture) + ".bmp");
            using var stop = new CancellationTokenSource();
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = stop.Token }, async (i, ct) =>
                {
                    await Watching.QuietAsync(ct);
                    var (code, _) = await RunAsync(["-threads", "1", "-skip_frame", "nokey", "-noaccurate_seek", "-ss", (i * 10).ToString(CultureInfo.InvariantCulture), "-i", mediaPath,
                        "-an", "-sn", "-dn", "-frames:v", "1", "-filter_threads", "1", "-vf", Fit + ",format=bgr24", "-update", "1", Frame(i)], FrameTimeout, ct);
                    // A file without an index is read from the beginning on every jump: reading it once is faster.
                    if (File.Exists(Frame(i))) Interlocked.Increment(ref seen);
                    if (code is null || (Volatile.Read(ref seen) == 0 && Volatile.Read(ref done) >= 8)) { stop.Cancel(); return; }
                    Update(id, "probing", 2 + 85 * Interlocked.Increment(ref done) / count, null);
                });
            }
            catch (OperationCanceledException) { return false; }
            if (stop.IsCancellationRequested) return false;
            // The sound may last longer than the picture: places after its end repeat the last frame. Many gaps earlier mean a damaged index.
            var found = Enumerable.Range(0, count).Where(i => File.Exists(Frame(i))).ToArray();
            if (found.Length == 0 || found[^1] < count / 2 || found[^1] + 1 - found.Length > Math.Max(2, count / 10)) return false;
            var last = Frame(found[0]);
            for (var i = 0; i < count; i++) if (File.Exists(Frame(i))) last = Frame(i); else File.Copy(last, Frame(i));
            var (tiled, _) = await RunAsync(["-f", "image2", "-framerate", "1", "-start_number", "0", "-i", Path.Combine(frames, "%05d.bmp"),
                "-vf", "tile=10x10,scale=out_range=pc,format=yuvj420p", "-q:v", "4", "-fps_mode", "passthrough", "-start_number", "0", Path.Combine(dir, "%03d.jpg")], TimeSpan.FromMinutes(5));
            return tiled == 0;
        }
        finally { try { Directory.Delete(frames, true); } catch (IOException) { /* removed before the next run */ } }
    }
    private async Task ReadWholeAsync(string mediaPath, string dir)
    {
        foreach (var old in Directory.GetFiles(dir, "*.jpg")) File.Delete(old);
        var (code, err) = await RunAsync(["-threads", "2", "-skip_frame", "nokey", "-readrate", "20", "-i", mediaPath, "-an", "-sn", "-filter_threads", "1",
            "-vf", "fps=1/10:start_time=0," + Fit + ",format=yuvj420p,tile=10x10", "-q:v", "4", "-fps_mode", "passthrough", "-start_number", "0", Path.Combine(dir, "%03d.jpg")], Timeout.InfiniteTimeSpan);
        if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "FFmpeg zakończył się błędem." : err.Trim());
    }
    // Code is null when FFmpeg did not finish in time.
    private async Task<(int? Code, string Error)> RunAsync(string[] args, TimeSpan limit, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo { FileName = Environment.GetEnvironmentVariable("KINORA_FFMPEG_PATH") ?? "ffmpeg", UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. args]) start.ArgumentList.Add(a);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Nie udało się uruchomić FFmpeg.");
        _running[process] = 0;
        try
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already finished */ }
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(limit);
            try { await process.WaitForExitAsync(timer.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { /* already finished */ }
                await process.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                return (null, "");
            }
            return (process.ExitCode, await stderr);
        }
        finally { _running.TryRemove(process, out _); }
    }
    private void Update(long id, string state, int progress, string? error) => _jobs[id] = new TrickplayJob(id, state, progress, error, DateTimeOffset.UtcNow);
    private static async Task<double> ProbeDurationAsync(string path)
    {
        var exe = Environment.GetEnvironmentVariable("KINORA_FFPROBE_PATH") ?? "ffprobe";
        var p = new ProcessStartInfo { FileName = exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path }) p.ArgumentList.Add(a);
        using var proc = Process.Start(p) ?? throw new InvalidOperationException("Nie można uruchomić ffprobe.");
        var output = await proc.StandardOutput.ReadToEndAsync(); await proc.WaitForExitAsync();
        return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
    private static async Task WriteVttAsync(string path, double duration, int spriteCount)
    {
        var b = new StringBuilder("WEBVTT\n\n");
        var count = (int)Math.Ceiling(duration / 10.0);
        for (var i = 0; i < count; i++)
        {
            var start = i * 10.0; var end = Math.Min(duration, start + 10.0);
            var sheet = i / 100; if (sheet >= spriteCount) break;
            var x = (i % 10) * 160; var y = ((i / 10) % 10) * 90;
            b.Append(Time(start)).Append(" --> ").Append(Time(end)).Append('\n');
            b.Append($"{sheet:000}.jpg#xywh={x},{y},160,90\n\n");
        }
        await File.WriteAllTextAsync(path, b.ToString());
    }
    private static string Time(double seconds) { var t = TimeSpan.FromSeconds(seconds); return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.000"; }
    private sealed record TrickplayJob(long MediaId, string Status, int Progress, string? Error, DateTimeOffset? UpdatedUtc);
}
