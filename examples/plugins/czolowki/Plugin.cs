// Plugin Kinory: znajduje czołówki i napisy końcowe seriali. Aplikacje pokazują wtedy „Pomiń czołówkę” i kartę następnego odcinka.
// Porównuje dźwięk z początku i z końca odcinków jednego sezonu: czołówka i napisy końcowe to fragmenty, które się powtarzają.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;

[Plugin("Pomiń czołówkę", "1.1", Author = "gekomod", Description = "Znajduje czołówki i napisy końcowe seriali po powtarzającym się dźwięku. Aplikacje pokazują wtedy przycisk „Pomiń czołówkę” i kartę następnego odcinka.")]
[Setting("from", "Pracuj od godziny", Kind = SettingKind.Number, Default = "1", Help = "Od 0 do 23, według zegara serwera.")]
[Setting("to", "Pracuj do godziny", Kind = SettingKind.Number, Default = "6", Help = "Pliki są czytane po jednym i powoli. Gdy ktoś ogląda film, plugin czeka.")]
public class IntroPlugin : KinoraPlugin
{
    sealed record Season(string Key, string Series, int Number, List<MediaItem> Episodes)
    {
        /// <summary>Changes when an episode comes, goes or gets another file.</summary>
        public string Content => string.Join(";", Episodes.Select(e => $"{e.Id}:{e.SizeBytes}"));
    }
    /// <summary>Found: how many episodes have an intro. Credits: how many have closing credits; -1 when an older version of the plugin did not look for them.</summary>
    sealed record Result(string Content, int Found, double From, double To, int Credits = -1, double CreditsFrom = 0, double CreditsTo = 0);

    static readonly TimeSpan Part = TimeSpan.FromMinutes(10), Ending = TimeSpan.FromMinutes(7);
    readonly object _lock = new();
    Dictionary<string, Result> _results = [];
    readonly Dictionary<string, DateTime> _later = [];
    readonly Dictionary<string, int> _failures = [];
    readonly HashSet<string> _now = [];
    int _from, _to;
    string? _working;
    string StateFile => Path.Combine(Kinora.DataFolder, "czolowki.json");
    string PrintFile(MediaItem e, bool ending) => Path.Combine(Kinora.DataFolder, $"{e.Id}-{e.SizeBytes}.{(ending ? "koniec" : "dzwiek")}");
    bool Read(MediaItem e) => File.Exists(PrintFile(e, false)) && File.Exists(PrintFile(e, true));
    /// <summary>At most 40% of the episode, so that the beginning and the ending never meet.</summary>
    static TimeSpan Length(MediaItem e, TimeSpan most) => e.Duration is { TotalSeconds: > 60 } all && all * 0.4 < most ? all * 0.4 : most;
    /// <summary>Call it under the lock.</summary>
    bool Ready(Season s) => _results.GetValueOrDefault(s.Key) is { Credits: >= 0 } r && r.Content == s.Content;

    public override TimeSpan? Every => TimeSpan.FromSeconds(10);

    public override Task StartAsync(CancellationToken stop)
    {
        if (!int.TryParse(Kinora.Setting("from"), out _from) || !int.TryParse(Kinora.Setting("to"), out _to) || _from is < 0 or > 23 || _to is < 0 or > 23) throw new Exception("Godziny to liczby od 0 do 23.");
        if (_from == _to) throw new Exception("Godziny początku i końca muszą być różne.");
        try { _results = JsonSerializer.Deserialize<Dictionary<string, Result>>(File.ReadAllText(StateFile)) ?? []; } catch (Exception e) when (e is IOException or JsonException) { /* first start */ }
        return Task.CompletedTask;
    }

    bool Night => DateTime.Now.Hour is var h && (_from < _to ? h >= _from && h < _to : h >= _from || h < _to);

    async Task<List<Season>> SeasonsAsync() => (await Kinora.GetMediaAsync())
        .Where(m => m.Type == "episode" && m.Season is > 0 && m.SeriesTitle != null && m.SizeBytes > 0)
        .GroupBy(m => (m.Library, m.SeriesTitle, m.Season))
        .Select(g => new Season($"{g.Key.Library}|{g.Key.SeriesTitle}|{g.Key.Season}", g.Key.SeriesTitle!, g.Key.Season!.Value, [.. g.OrderBy(e => e.Episode ?? 0).ThenBy(e => e.Id)]))
        .Where(s => s.Episodes.Count > 1).OrderBy(s => s.Series, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Number).ToList();

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        var until = DateTime.UtcNow.AddSeconds(50);
        while (DateTime.UtcNow < until && await StepAsync(stop)) { }
    }

    /// <summary>Reads one episode or compares one season, and between them checks whether somebody has started a film. False when there is nothing to do now.</summary>
    async Task<bool> StepAsync(CancellationToken stop)
    {
        lock (_lock) if (_now.Count == 0 && !Night) return false;
        if (await Kinora.IsAnyoneWatchingAsync()) return false;
        var seasons = await SeasonsAsync();
        Season? season;
        lock (_lock)
        {
            _now.RemoveWhere(k => seasons.All(s => s.Key != k));
            season = seasons.FirstOrDefault(s => _now.Contains(s.Key))
                ?? (Night ? seasons.FirstOrDefault(s => !Ready(s) && _later.GetValueOrDefault(s.Key) < DateTime.UtcNow) : null);
            _working = season == null ? null : $"{season.Series}, sezon {season.Number}";
        }
        try
        {
            if (season == null) { Clean(seasons); return false; }
            if (season.Episodes.FirstOrDefault(e => !Read(e)) is { } next)
            {
                var ending = File.Exists(PrintFile(next, false));
                var file = PrintFile(next, ending);
                uint[] print = [];
                try
                {
                    // Without the length of the file nobody knows where its ending is.
                    if (!ending) print = Sound.Print(await Kinora.ReadAudioAsync(next.Id, TimeSpan.Zero, Length(next, Part), Sound.Rate, stop));
                    else if (next.Duration is { TotalSeconds: > 60 } all) print = Sound.Print(await Kinora.ReadAudioAsync(next.Id, all - Length(next, Ending), Length(next, Ending), Sound.Rate, stop));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The disk may only be away for a while. A file that is there and fails again has no usable sound.
                    var again = _failures[file] = _failures.GetValueOrDefault(file) + 1;
                    if (again < 2 || !File.Exists(next.Path))
                    {
                        lock (_lock) { _later[season.Key] = DateTime.UtcNow.AddHours(6); _now.Remove(season.Key); }
                        await Kinora.LogAsync("Nie odczytano dźwięku odcinka", $"{season.Series} S{season.Number:00}E{next.Episode:00}: {e.Message}", warning: true);
                        return true;
                    }
                }
                var bytes = new byte[print.Length * 4];
                Buffer.BlockCopy(print, 0, bytes, 0, bytes.Length);
                await File.WriteAllBytesAsync(file + ".part", bytes, stop);
                File.Move(file + ".part", file, true);
                return true;
            }
            await CompareAsync(season, stop);
            return true;
        }
        finally { lock (_lock) _working = null; }
    }

    async Task<List<uint[]>> PrintsAsync(Season season, bool ending, CancellationToken stop)
    {
        var prints = new List<uint[]>();
        foreach (var e in season.Episodes)
        {
            var bytes = await File.ReadAllBytesAsync(PrintFile(e, ending), stop);
            var print = new uint[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, print, 0, print.Length * 4);
            prints.Add(print);
        }
        return prints;
    }

    async Task CompareAsync(Season season, CancellationToken stop)
    {
        var (beginnings, endings) = (await PrintsAsync(season, false, stop), await PrintsAsync(season, true, stop));
        var (intros, credits) = await Task.Run(() => (Sound.Repeated(beginnings, Sound.LongestIntro, stop), Sound.Repeated(endings, Sound.LongestCredits, stop)), stop);
        for (var i = 0; i < season.Episodes.Count; i++)
        {
            var e = season.Episodes[i];
            await Kinora.SetIntroAsync(e.Id, intros[i] is { } x ? TimeSpan.FromSeconds(x.Start) : null, intros[i] is { } y ? TimeSpan.FromSeconds(y.End) : null);
            var from = e.Duration is { } all ? all - Length(e, Ending) : TimeSpan.Zero;
            await Kinora.SetCreditsAsync(e.Id, credits[i] is { } a ? from + TimeSpan.FromSeconds(a.Start) : null, credits[i] is { } b ? from + TimeSpan.FromSeconds(b.End) : null);
        }
        static (int Count, double From, double To) Sum((double Start, double End)?[] all) => all.OfType<(double Start, double End)>().Select(x => x.End - x.Start).ToList() is { Count: > 0 } l ? (l.Count, l.Min(), l.Max()) : (0, 0, 0);
        var (intro, credit) = (Sum(intros), Sum(credits));
        string state;
        lock (_lock)
        {
            _results[season.Key] = new(season.Content, intro.Count, intro.From, intro.To, credit.Count, credit.From, credit.To);
            _now.Remove(season.Key);
            state = JsonSerializer.Serialize(_results);
        }
        await SaveAsync(state, stop);
    }

    async Task SaveAsync(string state, CancellationToken stop) { await File.WriteAllTextAsync(StateFile + ".part", state, stop); File.Move(StateFile + ".part", StateFile, true); }

    /// <summary>Removes what belongs to files that are gone. An empty library is more likely a missing disk.</summary>
    void Clean(List<Season> seasons)
    {
        if (seasons.Count == 0) return;
        var used = seasons.SelectMany(s => s.Episodes).SelectMany(e => new[] { PrintFile(e, false), PrintFile(e, true) }).ToHashSet();
        foreach (var file in Directory.GetFiles(Kinora.DataFolder, "*.dzwiek").Concat(Directory.GetFiles(Kinora.DataFolder, "*.koniec"))) if (!used.Contains(file)) File.Delete(file);
    }

    public override async Task<string> PageAsync(PageRequest request, CancellationToken stop)
    {
        var seasons = await SeasonsAsync();
        if (request.Action.StartsWith("teraz-") && seasons.FirstOrDefault(s => Code(s) == request.Action[6..]) is { } chosen) lock (_lock) { _now.Add(chosen.Key); _later.Remove(chosen.Key); }
        if (request.Action == "stop") lock (_lock) _now.Clear();
        var watching = await Kinora.IsAnyoneWatchingAsync();
        static string Time(double s) => $"{(int)s / 60}:{(int)s % 60:00}";
        static string H(string text) => WebUtility.HtmlEncode(text);
        lock (_lock)
        {
            var html = new StringBuilder();
            var ready = seasons.Count(Ready);
            var state = _now.Count > 0 || Night ? watching ? "Czekam, bo ktoś ogląda film." : _working != null ? "Pracuję: " + H(_working) : ready == seasons.Count ? "Wszystko sprawdzone." : "Zaraz zacznę." : $"Zacznę o {_from}:00.";
            html.Append($"<div class=\"card pad\"{(_now.Count > 0 ? " data-refresh=\"5\"" : "")}><p><strong>Sprawdzone sezony: {ready} z {seasons.Count}</strong></p><p class=\"muted\">{state}</p>{(_now.Count > 0 ? "<button class=\"pill\" data-action=\"stop\">Przerwij</button>" : "")}</div>");
            if (seasons.Count == 0) return html.Append("<p class=\"card pad muted\">Nie ma sezonu z co najmniej dwoma odcinkami.</p>").ToString();
            html.Append("<div class=\"card pad\"><table class=\"t\"><thead><tr><th>Serial</th><th>Sezon</th><th>Czołówka</th><th>Napisy końcowe</th><th></th></tr></thead><tbody>");
            foreach (var s in seasons)
            {
                var r = _results.GetValueOrDefault(s.Key);
                var read = s.Episodes.Count(Read);
                string Found(int count, double from, double to) => count == 0 ? "Nie znaleziono" : $"{count} z {s.Episodes.Count} odcinków, {(Time(from) == Time(to) ? Time(from) : Time(from) + "–" + Time(to))}";
                var waits = read == 0 ? "<span class=\"muted\">Czeka</span>" : $"<span class=\"muted\">Przeczytane odcinki: {read} z {s.Episodes.Count}</span>";
                var (text, credits) = r == null || r.Content != s.Content ? (waits, waits) : (Found(r.Found, r.From, r.To), r.Credits < 0 ? waits : Found(r.Credits, r.CreditsFrom, r.CreditsTo));
                html.Append($"<tr><th scope=\"row\">{H(s.Series)}</th><td>{s.Number}</td><td>{text}</td><td>{credits}</td><td>{(_now.Contains(s.Key) ? "<span class=\"accent\">W kolejce</span>" : $"<button class=\"pill\" data-action=\"teraz-{Code(s)}\">Sprawdź teraz</button>")}</td></tr>");
            }
            return html.Append("</tbody></table></div>").ToString();
        }
    }

    static string Code(Season s) => s.Episodes[0].Id.ToString();
}

/// <summary>
/// Turns sound into 32 bits for every eighth of a second: does the energy grow between neighbouring tones and moments. Volume and codec hardly change them,
/// so the same music has mostly the same bits, and unrelated sound agrees in half of them.
/// </summary>
static class Sound
{
    public const int Rate = 5512;
    const int Size = 2048, Hop = 689, Bands = 33, Window = 48;
    const double Step = (double)Hop / Rate, Limit = 0.36, Shortest = 15;
    public const double LongestIntro = 150, LongestCredits = 240;

    public static uint[] Print(short[] sound)
    {
        var count = sound.Length < Size ? 0 : (sound.Length - Size) / Hop + 1;
        var edges = Enumerable.Range(0, Bands + 1).Select(i => (int)Math.Round(250 * Math.Pow(2000.0 / 250, i / (double)Bands) * Size / Rate)).ToArray();
        for (var i = 1; i < edges.Length; i++) edges[i] = Math.Max(edges[i], edges[i - 1] + 1);
        var (print, before, now, data) = (new uint[count], new double[Bands], new double[Bands], new Complex[Size]);
        for (var n = 0; n < count; n++)
        {
            double loud = 0;
            for (var i = 0; i < Size; i++) { double v = sound[n * Hop + i]; loud += v * v; data[i] = v * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Size - 1))); }
            Transform(data);
            for (var b = 0; b < Bands; b++) { now[b] = 0; for (var i = edges[b]; i < edges[b + 1]; i++) now[b] += data[i].Real * data[i].Real + data[i].Imaginary * data[i].Imaginary; }
            uint bits = 0;
            for (var b = 0; b < Bands - 1; b++) if (now[b] - now[b + 1] - (before[b] - before[b + 1]) > 0) bits |= 1u << b;
            // Silence is the same everywhere, so it must not count as a match: 0 marks it.
            print[n] = Math.Sqrt(loud / Size) < 40 ? 0 : bits == 0 ? 1 : bits;
            (before, now) = (now, before);
        }
        return print;
    }

    static void Transform(Complex[] a)
    {
        for (int i = 1, j = 0; i < a.Length; i++)
        {
            var bit = a.Length >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }
        for (var len = 2; len <= a.Length; len <<= 1)
        {
            var turn = Complex.FromPolarCoordinates(1, -2 * Math.PI / len);
            for (var i = 0; i < a.Length; i += len)
            {
                var w = Complex.One;
                for (var k = 0; k < len / 2; k++, w *= turn) { var (u, v) = (a[i + k], a[i + k + len / 2] * w); a[i + k] = u + v; a[i + k + len / 2] = u - v; }
            }
        }
    }

    /// <summary>The longest common part of two episodes: its place in each and the length, in steps. Two copies of one episode have nothing to find.</summary>
    static (int A, int B, int Length)? Common(uint[] a, uint[] b, double longest)
    {
        var (best, most) = (default((int A, int B, int Length)?), (int)(Shortest / Step));
        for (var shift = -(b.Length - Window); shift <= a.Length - Window; shift++)
        {
            var (i0, end) = (Math.Max(0, shift), Math.Min(a.Length, b.Length + shift));
            if (end - i0 < most) continue;
            int sum = 0, first = -1, last = -1;
            for (var i = i0; i < end; i++)
            {
                sum += Miss(a[i], b[i - shift]);
                if (i - i0 >= Window) sum -= Miss(a[i - Window], b[i - Window - shift]);
                if (i - i0 < Window - 1) continue;
                if (sum <= Limit * 32 * Window) { if (first < 0 || i - last > Window / 2) first = i == i0 + Window - 1 ? i0 + Window / 2 : i; last = i; }
                // The sound that repeats up to the very end has no later window to show it.
                var length = last - first + 1 + (i == end - 1 ? Window / 2 : 0);
                if (first >= 0 && last == i && length > most) { most = length; best = (first - Window / 2, first - Window / 2 - shift, most); }
            }
        }
        if (best is not { } x || x.Length * Step > longest || x.Length >= 0.6 * Math.Min(a.Length, b.Length)) return null;
        // Silence next to the music does not belong to it.
        var (from, to) = (0, x.Length);
        while (from < to && (a[x.A + from] == 0 || b[x.B + from] == 0)) from++;
        while (to > from && (a[x.A + to - 1] == 0 || b[x.B + to - 1] == 0)) to--;
        return (to - from) * Step < Shortest ? null : (x.A + from, x.B + from, to - from);
        static int Miss(uint x, uint y) => x == 0 || y == 0 ? 16 : BitOperations.PopCount(x ^ y);
    }

    /// <summary>An intro or closing credits have to repeat in two other episodes; in a season of two, in the other one.</summary>
    public static (double Start, double End)?[] Repeated(List<uint[]> prints, double longest, CancellationToken stop)
    {
        var found = prints.Select(_ => new List<(int Start, int End)>()).ToArray();
        for (var i = 0; i < prints.Count; i++)
            for (var j = i + 1; j < prints.Count && j <= i + 4; j++)
            {
                stop.ThrowIfCancellationRequested();
                if (Common(prints[i], prints[j], longest) is not { } x) continue;
                found[i].Add((x.A, x.A + x.Length)); found[j].Add((x.B, x.B + x.Length));
            }
        var needed = prints.Count(p => p.Length > 0) > 2 ? 2 : 1;
        return found.Select(list =>
        {
            var near = (int)(6 / Step);
            var same = list.Select(x => list.Where(y => Math.Abs(x.Start - y.Start) <= near && Math.Abs(x.End - y.End) <= near).ToList()).MaxBy(g => g.Count);
            if (same == null || same.Count < needed) return ((double, double)?)null;
            var (start, end) = (same.Select(x => x.Start).Order().ElementAt(same.Count / 2) * Step, same.Select(x => x.End).Order().ElementAt(same.Count / 2) * Step);
            // The edge is found within a second; better to hear the last note than to lose the first word.
            return (start < 1 ? 0 : start, end - 0.75);
        }).ToArray();
    }
}
