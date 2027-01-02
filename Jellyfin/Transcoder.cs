using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace KINORA.Server;

public sealed record TranscodeSettings(bool Enabled, int Limit, int MaxHeight);

/// <summary>What the app asked for in PlaybackInfo.</summary>
public sealed record TranscodeRequest(string[] VideoCodecs, string[] AudioCodecs, int MaxChannels, int? MaxWidth, int MaxBitrate, bool CopyVideo, bool CopyAudio, int? AudioIndex)
{
    public static TranscodeRequest? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !Flag(body, "EnableTranscoding", true) || Flag(body, "EnableDirectPlay", true)) return null;
        var profile = body.TryGetProperty("DeviceProfile", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("TranscodingProfiles", out var all) && all.ValueKind == JsonValueKind.Array
            ? all.EnumerateArray().FirstOrDefault(p => Text(p, "Protocol") == "hls") : default;
        if (profile.ValueKind != JsonValueKind.Object) return null;
        int? width = null;
        if (profile.TryGetProperty("Conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array)
            foreach (var c in conditions.EnumerateArray())
                if (Text(c, "Property") == "Width" && Text(c, "Condition") == "LessThanEqual") width = Number(c, "Value");
        return new(List(profile, "VideoCodec", "h264"), List(profile, "AudioCodec", "aac"), Math.Clamp(Number(profile, "MaxAudioChannels") ?? 2, 1, 8), width,
            Math.Clamp(Number(body, "MaxStreamingBitrate") ?? 80_000_000, 500_000, 200_000_000), Flag(body, "AllowVideoStreamCopy", true), Flag(body, "AllowAudioStreamCopy", true), Number(body, "AudioStreamIndex"));
    }

    static string[] List(JsonElement e, string key, string fallback) => (Text(e, key) ?? fallback).ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static string? Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool Flag(JsonElement e, string key, bool fallback) => e.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;
    static int? Number(JsonElement e, string key) => !e.TryGetProperty(key, out var v) ? null
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) || v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out n) ? n : null;
}

/// <summary>
/// Prepares films for devices that cannot play the original: an HLS stream cut into short segments. The playlist lists the whole
/// film at once; FFmpeg works just ahead of the viewer and starts again elsewhere when the viewer seeks.
/// </summary>
sealed class Transcoder(string dataDir, Database db, EventLogStore events, ILogger<Transcoder> logger) : BackgroundService
{
    public const int Seconds = 4;
    const int Ahead = 24, Resume = 12, Behind = 6;
    static readonly TimeSpan Idle = TimeSpan.FromSeconds(90), Forget = TimeSpan.FromHours(6);

    public sealed class Job
    {
        public required string Id { get; init; }
        public required long UserId { get; init; }
        public required string DeviceKey { get; init; }
        public required string Device { get; init; }
        public required Entry Item { get; init; }
        public required string Folder { get; init; }
        public required bool CopyVideo { get; init; }
        public required string Description { get; init; }
        public required Func<int, List<string>> Arguments { get; init; }
        public int Segments { get; init; }
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal Process? Process;
        internal int Head, Wanted, Failures;
        internal bool Paused, Closed;
        internal DateTime Used = DateTime.UtcNow;
        internal readonly ConcurrentQueue<string> Errors = new();
        internal bool Running => Process is { HasExited: false };
        internal string File(int n) => Path.Combine(Folder, n + ".ts");
    }

    readonly ConcurrentDictionary<string, Job> _jobs = new();
    readonly string _root = Path.Combine(dataDir, "cache", "transcode");

    public async Task<TranscodeSettings> SettingsAsync() => new(await db.GetSettingAsync("transcode_enabled") != "0",
        int.TryParse(await db.GetSettingAsync("transcode_limit"), out var n) ? Math.Clamp(n, 1, 16) : 2,
        int.TryParse(await db.GetSettingAsync("transcode_height"), out var h) && h is 720 or 1080 or 2160 ? h : 1080);

    public async Task SaveAsync(TranscodeSettings s)
    {
        await db.SetSettingAsync("transcode_enabled", s.Enabled ? "1" : "0");
        await db.SetSettingAsync("transcode_limit", Math.Clamp(s.Limit, 1, 16).ToString());
        await db.SetSettingAsync("transcode_height", (s.MaxHeight is 720 or 2160 ? s.MaxHeight : 1080).ToString());
        if (!s.Enabled) foreach (var job in _jobs.Values) await CloseAsync(job);
    }

    /// <summary>Somebody is watching a film whose picture is being prepared now.</summary>
    public bool Busy => _jobs.Values.Any(j => j.Running && !j.CopyVideo);

    public object[] Active() => _jobs.Values.Where(j => j.Running).OrderBy(j => j.Id).Select(j => (object)new
    {
        title = j.Item.Row.SeriesTitle ?? j.Item.Name, seasonNumber = j.Item.SeasonNumber, episodeNumber = j.Item.Number, device = j.Device, description = j.Description,
        waiting = j.Paused, readySeconds = Math.Max(0, j.Head - j.Wanted) * Seconds
    }).ToArray();

    /// <summary>Returns null when the server may not or cannot prepare this file.</summary>
    public async Task<(Job? Job, string? Refusal)> OpenAsync(Entry e, TranscodeRequest r, long userId, string deviceKey, string device)
    {
        var settings = await SettingsAsync();
        if (!settings.Enabled) return (null, "Przetwarzanie wideo jest wyłączone w panelu, w zakładce „Kodeki / Transkodowanie”.");
        if (!(await CodecReport.Tools.GetAsync()).Available) return (null, "Na serwerze nie ma FFmpeg.");
        var video = e.Probe?.Streams.FirstOrDefault(s => s.Type == "Video");
        if (video == null || e.Probe!.Duration <= 0) return (null, "Pliku nie da się odczytać.");
        // A device watches one film at a time; the previous stream only wastes the processor.
        foreach (var old in _jobs.Values.Where(j => j.DeviceKey == deviceKey)) await CloseAsync(old);

        var copy = CanCopy(video, r, e.Probe.Container);
        if (!copy && _jobs.Values.Count(j => j.Running && !j.CopyVideo) >= settings.Limit) return (null, $"Serwer przetwarza już {settings.Limit} filmy naraz. Limit zmienisz w zakładce „Kodeki / Transkodowanie”.");
        var tracks = e.Probe.Streams.Where(s => s.Type == "Audio").ToList();
        var audio = tracks.FirstOrDefault(s => s.Index == r.AudioIndex) ?? tracks.FirstOrDefault(s => s.Default) ?? tracks.FirstOrDefault();
        var threads = Math.Clamp(Environment.ProcessorCount / settings.Limit, 2, 8);
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(_root, id);
        Directory.CreateDirectory(folder);
        var (encoded, sound) = (copy ? [] : Video(video, r, settings.MaxHeight), Audio(audio, r));
        var job = new Job
        {
            Id = id, UserId = userId, DeviceKey = deviceKey, Device = device, Item = e, Folder = folder, CopyVideo = copy,
            Segments = Math.Max(1, (int)Math.Ceiling((e.Probe.Duration - 0.5) / Seconds)),
            Description = $"Obraz: {(copy ? "bez zmian" : CodecReport.Name(video.Codec!) + " → H.264")} · dźwięk: {(audio == null ? "brak" : sound.Contains("copy") ? "bez zmian" : CodecReport.Name(audio.Codec ?? "?") + " → " + (sound.Contains("ac3") ? "Dolby Digital" : "AAC"))}",
            Arguments = first => Build(e.Row.Path, folder, video, audio, copy, encoded, sound, threads, first)
        };
        _jobs[id] = job;
        return (job, null);
    }

    public Job? Find(string id, long userId) => _jobs.TryGetValue(id, out var job) && job.UserId == userId ? job : null;
    public void Touch(string? id, long userId) { if (id != null && Find(id, userId) is { } job) job.Used = DateTime.UtcNow; }
    public async Task CloseAsync(string? id, long userId) { if (id != null && Find(id, userId) is { } job) await CloseAsync(job); }

    public static string Playlist(Job job, string token)
    {
        var text = new StringBuilder($"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{Seconds + 1}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        for (var n = 0; n < job.Segments; n++)
        {
            var length = n < job.Segments - 1 ? Seconds : Math.Max(0.5, job.Item.Probe!.Duration - n * Seconds);
            text.Append("#EXTINF:").Append(length.ToString("0.000", CultureInfo.InvariantCulture)).Append(",\n").Append(n).Append(".ts?ApiKey=").Append(Uri.EscapeDataString(token)).Append('\n');
        }
        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }

    /// <summary>Path of a finished segment, "" when the film ended earlier than announced, null when it cannot be made.</summary>
    public async Task<string?> SegmentAsync(Job job, int n, CancellationToken cancel)
    {
        if (n < 0 || n >= job.Segments) return null;
        Process? process;
        await job.Gate.WaitAsync(cancel);
        try
        {
            if (job.Closed) return null;
            job.Used = DateTime.UtcNow;
            job.Wanted = n;
            Advance(job);
            if (File.Exists(job.File(n))) { if (job.Paused && job.Head - n < Resume) Signal(job, false); return job.File(n); }
            var finished = job.Process is { HasExited: true, ExitCode: 0 };
            if (finished && n >= job.Head && job.Head > 0 && n - job.Head < 5) return "";
            if (!job.Running || n < job.Head || n > job.Head + 4)
            {
                if (job.Failures >= 3) return null;
                Start(job, n);
            }
            else if (job.Paused) Signal(job, false);
            process = job.Process;
        }
        finally { job.Gate.Release(); }

        for (var limit = Stopwatch.StartNew(); limit.Elapsed < TimeSpan.FromSeconds(45);)
        {
            if (File.Exists(job.File(n))) return job.File(n);
            if (job.Closed || job.Process != process) return null; // the viewer has moved elsewhere
            if (process!.HasExited)
            {
                if (File.Exists(job.File(n))) return job.File(n);
                if (process.ExitCode == 0) return "";
                job.Failures++;
                var reason = string.Join(" ", job.Errors.TakeLast(2));
                logger.LogWarning("FFmpeg zakończył się kodem {Code}: {Reason}", process.ExitCode, reason);
                await events.WriteAsync("error", "transcoding", "Nie udało się przetworzyć filmu", $"{job.Item.Name}: {reason}");
                return null;
            }
            await Task.Delay(80, cancel);
        }
        return null;
    }

    /// <summary>
    /// The TV app first asks for "h264,hevc" when only the sound is the problem. It asks for "h264" alone after the picture itself
    /// failed, so repeating the same picture would fail again.
    /// </summary>
    static bool CanCopy(ProbeStream video, TranscodeRequest r, string? container) => r.CopyVideo && r.VideoCodecs.Length > 1 && r.VideoCodecs.Contains(video.Codec)
        && container is "mkv" or "mp4" or "ts" && (video.Codec == "h264" && video.BitDepth is null or 8 || video.Codec == "hevc" && video.BitDepth is null or <= 10)
        && (r.MaxWidth == null || video.Width <= r.MaxWidth);

    static List<string> Video(ProbeStream v, TranscodeRequest r, int maxHeight)
    {
        int width = Math.Min(r.MaxWidth ?? 7680, maxHeight * 16 / 9), height = Math.Min(maxHeight, width * 9 / 16);
        // The real output is never larger than the source, so the bitrate follows the smaller of the two.
        var lines = Math.Min(height, Math.Max(v.Height ?? height, (v.Width ?? width) * 9 / 16));
        var rate = Math.Min(r.MaxBitrate / 1000, lines switch { <= 480 => 3000, <= 720 => 6000, <= 1080 => 12000, _ => 30000 });
        return ["-vf", Filters(v, width, height), "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-rc-lookahead", "10", "-maxrate", rate + "k", "-bufsize", rate * 2 + "k", "-profile:v", "high"];
    }

    /// <summary>A picture no larger than this, with ordinary colours, that every device shows.</summary>
    internal static string Filters(ProbeStream v, int width, int height)
    {
        var filters = $"yadif=deint=interlaced,scale='min({width},iw)':'min({height},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
        if (v.Range is "HDR10" or "DOVI" or "HLG")
            filters += $",zscale=tin={(v.Range == "HLG" ? "arib-std-b67" : "smpte2084")}:min=bt2020nc:pin=bt2020:rin=tv:t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";
        return filters + ",format=yuv420p";
    }

    static List<string> Audio(ProbeStream? a, TranscodeRequest r)
    {
        if (a == null) return [];
        if (r.CopyAudio && r.AudioCodecs.Contains(a.Codec) && (a.Channels ?? 2) <= r.MaxChannels) return ["-c:a", "copy"];
        var channels = Math.Min(a.Channels ?? 2, r.MaxChannels);
        if (channels > 2) channels = channels >= 6 ? 6 : 2;
        return channels == 6 && r.AudioCodecs.Contains("ac3") ? ["-c:a", "ac3", "-b:a", "448k", "-ac", "6"] : ["-c:a", "aac", "-b:a", channels == 6 ? "384k" : "192k", "-ac", channels.ToString()];
    }

    static List<string> Build(string path, string folder, ProbeStream video, ProbeStream? audio, bool copy, List<string> encode, List<string> sound, int threads, int first)
    {
        var start = first * Seconds;
        List<string> a = ["-hide_banner", "-loglevel", "error", "-nostdin", "-threads", threads.ToString()];
        if (start > 0) a.AddRange(["-ss", start.ToString()]);
        if (start > 0 && copy) a.Add("-noaccurate_seek"); // sound from the same key frame as the picture
        a.AddRange(["-i", path, "-map", "0:" + video.Index]);
        if (audio != null) a.AddRange(["-map", "0:" + audio.Index]);
        a.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1"]);
        // A copied picture starts at an earlier key frame, so it keeps the times of the film; an encoded one starts exactly here.
        a.AddRange(copy ? ["-copyts", "-start_at_zero", "-c:v", "copy"] : ["-output_ts_offset", start.ToString(), "-copypriorss:a", "0"]);
        if (!copy)
        {
            a.AddRange(encode);
            // Key frames only where the segments begin; the muxer cuts at each of them.
            a.AddRange(["-threads", threads.ToString(), "-sc_threshold", "0", "-g", "9999", "-force_key_frames", $"expr:gte(t,n_forced*{Seconds})"]);
        }
        a.AddRange(sound);
        a.AddRange(["-avoid_negative_ts", "disabled", "-max_muxing_queue_size", "2048", "-f", "hls", "-hls_time", copy ? Seconds.ToString() : "2", "-hls_list_size", "0", "-hls_segment_type", "mpegts",
            "-hls_flags", copy ? "temp_file+split_by_time" : "temp_file", "-start_number", first.ToString(), "-hls_segment_filename", Path.Combine(folder, "%d.ts"), Path.Combine(folder, "list.m3u8")]);
        return a;
    }

    void Start(Job job, int first)
    {
        Kill(job);
        foreach (var f in Directory.Exists(job.Folder) ? Directory.GetFiles(job.Folder) : []) File.Delete(f);
        Directory.CreateDirectory(job.Folder);
        job.Head = first;
        job.Errors.Clear();
        var info = new ProcessStartInfo { FileName = Environment.GetEnvironmentVariable("KINORA_FFMPEG_PATH") ?? "ffmpeg", UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var x in job.Arguments(first)) info.ArgumentList.Add(x);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Nie udało się uruchomić FFmpeg.");
        process.ErrorDataReceived += (_, e) => { if (e.Data == null) return; job.Errors.Enqueue(e.Data); while (job.Errors.Count > 20) job.Errors.TryDequeue(out string? _); };
        process.BeginErrorReadLine();
        job.Process = process;
    }

    static void Advance(Job job) { while (File.Exists(job.File(job.Head))) job.Head++; }

    [DllImport("libc", EntryPoint = "kill")] static extern int SendSignal(int pid, int signal);
    static void Signal(Job job, bool pause)
    {
        if (job.Running && Pause(job.Process!, pause)) job.Paused = pause;
    }
    internal static bool Pause(Process process, bool pause) => OperatingSystem.IsLinux() && !process.HasExited && SendSignal(process.Id, pause ? 19 : 18) == 0; // SIGSTOP, SIGCONT

    static void Kill(Job job)
    {
        job.Paused = false;
        if (job.Process is not { } process) return;
        try { process.Kill(true); process.WaitForExit(3000); } catch { /* already finished */ }
    }

    async Task CloseAsync(Job job)
    {
        await job.Gate.WaitAsync();
        try { job.Closed = true; Kill(job); _jobs.TryRemove(job.Id, out _); Remove(job.Folder); }
        finally { job.Gate.Release(); }
    }

    static void Remove(string folder) { try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { /* a segment is still being sent; cleaned at the next start */ } }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Remove(_root);
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(1000, stop); } catch (OperationCanceledException) { break; }
            foreach (var job in _jobs.Values)
            {
                if (!await job.Gate.WaitAsync(0, CancellationToken.None)) continue;
                try
                {
                    var idle = DateTime.UtcNow - job.Used;
                    if (idle > Forget) { job.Closed = true; Kill(job); _jobs.TryRemove(job.Id, out _); Remove(job.Folder); continue; }
                    // The viewer left without saying so. The address stays valid: the next request starts FFmpeg again.
                    if (idle > Idle) { if (job.Running) { Kill(job); Remove(job.Folder); job.Process = null; } continue; }
                    Advance(job);
                    if (!job.Paused && job.Head - job.Wanted > Ahead) Signal(job, true);
                    foreach (var f in Directory.Exists(job.Folder) ? Directory.GetFiles(job.Folder, "*.ts") : [])
                        if (int.TryParse(Path.GetFileNameWithoutExtension(f), out var n) && n < job.Wanted - Behind) File.Delete(f);
                }
                catch (Exception e) { logger.LogWarning(e, "Porządkowanie przetwarzania nie powiodło się"); }
                finally { job.Gate.Release(); }
            }
        }
        foreach (var job in _jobs.Values) Kill(job);
        Remove(_root);
    }
}
