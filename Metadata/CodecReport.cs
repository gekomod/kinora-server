using System.Text.RegularExpressions;

namespace KINORA.Server;

/// <summary>Which files the Kinora apps can play as they are. For the rest the apps ask the server for a prepared stream (Transcoder).</summary>
public static class CodecReport
{
    public enum Verdict { Ok, Partial, Silent, NoVideo }
    public sealed record Device(string Id, string Name, string Rule);

    public static readonly Device[] Devices =
    [
        new("samsung", "Samsung", "Według specyfikacji Samsunga. Starsze i tańsze modele mogą obsługiwać mniej."),
        new("lg", "LG", "Według specyfikacji webOS 6 i nowszych. DTS działa tylko w wybranych modelach, dlatego liczymy go jako brak dźwięku."),
        new("switch", "Switch", "Konsola odtwarza oryginał do 1080p w H.264 (8 bitów) i do 720p w innych kodekach.")
    ];

    // developer.samsung.com, TV Video Specifications 2020 and 2023
    static readonly HashSet<string> SamsungVideo = ["h264", "hevc", "mpeg4", "msmpeg4v1", "msmpeg4v2", "msmpeg4v3", "mpeg1video", "mpeg2video", "vc1", "wmv1", "wmv2", "wmv3", "h263", "flv1", "vp6f", "vp8", "vp9", "av1", "mjpeg"];
    static readonly HashSet<string> SamsungAudio = ["ac3", "eac3", "aac", "mp1", "mp2", "mp3", "opus", "vorbis", "flac", "wmav1", "wmav2", "wmapro", "ac4"];
    static readonly HashSet<string> Large = ["h264", "hevc", "vp9", "av1"];

    // webostv.developer.lge.com, Video and Audio Formats (webOS TV 6.0 and 23): the answer depends on the container
    static readonly Dictionary<string, (HashSet<string> Video, HashSet<string> Audio)> Lg = new()
    {
        ["avi"] = (["mpeg4", "h264", "mjpeg"], ["mp1", "mp2", "mp3", "ac3"]),
        ["mp4"] = (["h264", "mpeg4", "hevc", "av1"], ["ac3", "eac3", "aac", "mp3"]),
        ["mkv"] = (["mpeg2video", "mpeg4", "h264", "vp8", "vp9", "hevc", "av1"], ["ac3", "eac3", "aac", "mp1", "mp2", "mp3"]),
        ["ts"] = (["h264", "mpeg2video", "hevc"], ["mp1", "mp2", "mp3", "ac3", "eac3", "aac"]),
        ["wmv"] = (["vc1", "wmv3"], ["wmav2", "wmapro"]),
        ["mpg"] = (["mpeg1video", "mpeg2video"], ["mp1", "mp2", "mp3", "ac3"])
    };

    public static (Verdict Verdict, string? Problem) Check(string device, string container, ProbeData probe)
    {
        var video = probe.Streams.FirstOrDefault(s => s.Type == "Video");
        var audio = probe.Streams.Where(s => s.Type == "Audio").ToList();
        if (video?.Codec is not { } codec) return (Verdict.NoVideo, "Plik nie zawiera obrazu");
        int width = video.Width ?? 0, height = video.Height ?? 0;
        // Matches needsTranscode() of the Switch app; its player decodes every audio format.
        if (device == "switch")
            return width > 1920 || height > 1088 ? (Verdict.NoVideo, $"Za duży obraz: {width}×{height}")
                : codec != "h264" && height > 720 ? (Verdict.NoVideo, $"{Name(codec)} powyżej 720p")
                : codec == "h264" && video.BitDepth > 8 ? (Verdict.NoVideo, "H.264 10-bitowe") : (Verdict.Ok, null);

        var lg = Lg.GetValueOrDefault(container);
        var pictures = device == "lg" ? lg.Video : SamsungVideo;
        var sounds = device == "lg" ? lg.Audio : SamsungAudio;
        if (pictures == null || sounds == null) return (Verdict.NoVideo, $"Format pliku {container.ToUpperInvariant()}");
        if (!pictures.Contains(codec)) return (Verdict.NoVideo, $"{Name(codec)} w pliku {container.ToUpperInvariant()}");
        if (codec == "h264" && (video.BitDepth > 8 || Regex.IsMatch(video.Profile ?? "", "4:2:2|4:4:4"))) return (Verdict.NoVideo, "H.264 10-bitowe lub 4:2:2");
        if (codec == "hevc" && (video.BitDepth > 10 || video.Profile == "Rext")) return (Verdict.NoVideo, "Nietypowy profil HEVC");
        if (!Large.Contains(codec) && (width > 1920 || height > 1088)) return (Verdict.NoVideo, $"{Name(codec)} powyżej 1080p");

        bool Plays(ProbeStream s) => s.Codec is { } c && (sounds.Contains(c) || c.StartsWith("pcm_") || c.StartsWith("adpcm_"));
        var mute = audio.Where(s => !Plays(s)).Select(s => Name(s.Codec ?? "?")).Distinct().ToList();
        if (mute.Count == 0) return (Verdict.Ok, null);
        var rest = audio.Where(Plays).Select(s => Name(s.Codec!)).Distinct().ToList();
        return rest.Count == 0 ? (Verdict.Silent, "Dźwięk tylko w " + string.Join(", ", mute))
            : (Verdict.Partial, $"Ścieżka {string.Join(", ", mute)} bez dźwięku, wybierz {string.Join(" lub ", rest)}");
    }

    /// <summary>The TV app turns to the server when the picture fails and for DTS and TrueHD sound, on LG also for Opus and Vorbis; other silent formats it does not recognise.</summary>
    static bool AppAsks(string device, Verdict verdict, ProbeData probe) => probe.Streams.Any(s => s.Type == "Video") && (device == "switch" || verdict != Verdict.Silent
        || probe.Streams.Where(s => s.Type == "Audio").Any(s => s.Codec is "dts" or "truehd" or "mlp" || device == "lg" && s.Codec is "opus" or "vorbis"));

    public static string Name(string codec) => codec switch
    {
        "h264" => "H.264", "hevc" => "HEVC (H.265)", "mpeg4" => "MPEG-4 (DivX/Xvid)", "msmpeg4v1" or "msmpeg4v2" or "msmpeg4v3" => "DivX 3", "mpeg2video" => "MPEG-2", "mpeg1video" => "MPEG-1",
        "vc1" => "VC-1", "wmv1" or "wmv2" or "wmv3" => "Windows Media Video", "av1" => "AV1", "vp8" => "VP8", "vp9" => "VP9", "mjpeg" => "Motion JPEG",
        "ac3" => "Dolby Digital", "eac3" => "Dolby Digital Plus", "truehd" => "Dolby TrueHD", "dts" => "DTS", "aac" => "AAC", "mp3" => "MP3", "mp2" => "MP2", "opus" => "Opus", "vorbis" => "Vorbis", "flac" => "FLAC",
        "subrip" => "SRT", "ass" or "ssa" => "ASS", "mov_text" => "Tekst MP4", "webvtt" => "WebVTT", "PGSSUB" => "PGS (obrazkowe)", "DVDSUB" => "VobSub (obrazkowe)", "DVBSUB" => "DVB (obrazkowe)",
        _ => codec.StartsWith("pcm_") ? "PCM" : codec.ToUpperInvariant()
    };

    internal static async Task<object> BuildAsync(JellyfinCatalog catalog, Transcoder transcoder, string? device, int page, int pageSize)
    {
        var chosen = Devices.FirstOrDefault(d => d.Id == device) ?? Devices[0];
        var tools = await Tools.GetAsync();
        var settings = await transcoder.SettingsAsync();
        var helps = settings.Enabled && tools.Available;
        var snapshot = await catalog.GetAsync();
        var all = snapshot.Movies.Concat(snapshot.Series.SelectMany(s => s.Episodes)).ToList();
        // Container stays null until the file has been read, and becomes "" when it could not be read.
        var known = all.Where(e => e.Probe?.Container is { Length: > 0 }).ToList();
        var broken = all.Where(e => e.Probe?.Container == "").ToList();

        object[] Count(string type) => known.SelectMany(e => e.Probe!.Streams.Where(s => s.Type == type && s.Codec != null).Select(s => s.Codec!).Distinct())
            .GroupBy(c => Name(c)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => (object)new { name = g.Key, files = g.Count(), server = tools.Available ? g.All(tools.CanDecode) : (bool?)null }).ToArray();

        var results = Devices.ToDictionary(d => d.Id, d => known.Select(e => { var r = Check(d.Id, e.Probe!.Container!, e.Probe); return (Entry: e, r.Verdict, r.Problem, Level: Level(d.Id, r.Verdict, e.Probe)); }).ToList());
        var rows = broken.Select(e => (Entry: e, Level: "broken", Problem: "Nie da się odczytać. Plik jest uszkodzony lub niepełny."))
            .Concat(results[chosen.Id].Where(x => x.Level != "ok").OrderBy(x => x.Level == "server").ThenByDescending(x => x.Verdict).Select(x => (x.Entry, x.Level, Problem: x.Problem!))).ToList();
        pageSize = Math.Clamp(pageSize, 1, 100);
        var pages = Math.Max(1, (rows.Count + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        return new
        {
            ffmpeg = new { available = tools.Available, version = tools.Version, video = tools.Video.Length, audio = tools.Audio.Length, subtitles = tools.Subtitles.Length },
            gpu = Gpu(), transcoding = settings, active = transcoder.Active(),
            files = all.Count, read = known.Count, broken = broken.Count, waiting = all.Count - known.Count - broken.Count,
            video = Count("Video"), audio = Count("Audio"), subtitles = Count("Subtitle"),
            devices = Devices.Select(d => new { d.Id, d.Name, d.Rule, ok = N(d.Id, "ok"), server = N(d.Id, "server"), partial = N(d.Id, "partial"), silent = N(d.Id, "silent"), video = N(d.Id, "video") }),
            device = chosen.Id, page, totalPages = pages, total = rows.Count,
            items = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(x => new
            {
                id = x.Entry.Row.Id, title = x.Entry.Row.SeriesTitle ?? x.Entry.Name, year = x.Entry.Row.Year, seasonNumber = x.Entry.SeasonNumber, episodeNumber = x.Entry.Number,
                poster = x.Entry.Row.Poster, path = x.Entry.Row.Path, level = x.Level, problem = x.Problem
            })
        };
        int N(string id, string level) => results[id].Count(x => x.Level == level);
        string Level(string id, Verdict v, ProbeData probe) => v == Verdict.Ok ? "ok" : helps && AppAsks(id, v, probe) ? "server" : v switch { Verdict.NoVideo => "video", Verdict.Silent => "silent", _ => "partial" };
    }

    /// <summary>A graphics chip that can process video exposes a render node; plain server display chips (Matrox, ASPEED) do not.</summary>
    static string? Gpu()
    {
        try
        {
            if (File.Exists("/dev/nvidia0")) return "NVIDIA";
            foreach (var node in Directory.Exists("/dev/dri") ? Directory.GetFiles("/dev/dri", "renderD*") : [])
            {
                var vendor = $"/sys/class/drm/{Path.GetFileName(node)}/device/vendor";
                return (File.Exists(vendor) ? File.ReadAllText(vendor).Trim() : "") switch { "0x8086" => "Intel", "0x1002" => "AMD", "0x10de" => "NVIDIA", _ => "Układ graficzny" };
            }
        }
        catch { /* no access to device files */ }
        return null;
    }

    /// <summary>What the installed FFmpeg can decode. Asked once; asked again only while FFmpeg is missing.</summary>
    public sealed record Tools(bool Available, string? Version, string[] Video, string[] Audio, string[] Subtitles)
    {
        static Tools? _ready;
        readonly HashSet<string> _all = [.. Video, .. Audio, .. Subtitles];
        public bool CanDecode(string codec) => _all.Contains(codec switch { "PGSSUB" => "hdmv_pgs_subtitle", "DVDSUB" => "dvd_subtitle", "DVBSUB" => "dvb_subtitle", _ => codec });

        public static async Task<Tools> GetAsync()
        {
            if (_ready is { } ready) return ready;
            try
            {
                var version = await LowPriority.RunAsync("ffmpeg", ["-version"], TimeSpan.FromSeconds(10));
                var codecs = await LowPriority.RunAsync("ffmpeg", ["-hide_banner", "-codecs"], TimeSpan.FromSeconds(10));
                // " DEV.LS h264   H.264 / AVC": D = can decode, third letter = kind
                var found = Regex.Matches(codecs.Output, @"^ D[E.]([VAS])[I.][L.][S.] (\S+)", RegexOptions.Multiline).Select(m => (Kind: m.Groups[1].Value, Name: m.Groups[2].Value)).ToList();
                if (codecs.Code != 0 || found.Count == 0) return new(false, null, [], [], []);
                string[] Of(string kind) => found.Where(x => x.Kind == kind).Select(x => x.Name).Order().ToArray();
                return _ready = new(true, Regex.Match(version.Output, @"^ffmpeg version (\S+)").Groups[1].Value, Of("V"), Of("A"), Of("S"));
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException) { return new(false, null, [], [], []); }
        }
    }
}
