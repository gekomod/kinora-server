// Plugin Kinory: znajduje czołówki seriali, a aplikacje pokazują wtedy przycisk „Pomiń czołówkę”.
// Porównuje dźwięk z początku odcinków jednego sezonu: czołówka to fragment, który się powtarza.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;

[Plugin("Pomiń czołówkę", "1.0", Author = "gekomod", Description = "Znajduje czołówki seriali po powtarzającym się dźwięku. Aplikacje pokazują wtedy przycisk „Pomiń czołówkę”.")]
[Setting("from", "Pracuj od godziny", Kind = SettingKind.Number, Default = "1", Help = "Od 0 do 23, według zegara serwera.")]
[Setting("to", "Pracuj do godziny", Kind = SettingKind.Number, Default = "6", Help = "Pliki są czytane po jednym i powoli. Gdy ktoś ogląda film, plugin czeka.")]
public class IntroPlugin : KinoraPlugin
{
    sealed record Season(string Key, string Series, int Number, List<MediaItem> Episodes)
    {
        /// <summary>Changes when an episode comes, goes or gets another file.</summary>
        public string Content => string.Join(";", Episodes.Select(e => $"{e.Id}:{e.SizeBytes}"));
    }
    /// <summary>Found: how many episodes have an intro.</summary>
    sealed record Result(string Content, int Found, double From, double To);

    static readonly TimeSpan Part = TimeSpan.FromMinutes(10);
    readonly object _lock = new();
    Dictionary<string, Result> _results = [];
    readonly Dictionary<string, DateTime> _later = [];
    readonly Dictionary<long, int> _failures = [];
    readonly HashSet<string> _now = [];
    int _from, _to;
    string? _working;
    string StateFile => Path.Combine(Kinora.DataFolder, "czolowki.json");
    string PrintFile(MediaItem e) => Path.Combine(Kinora.DataFolder, $"{e.Id}-{e.SizeBytes}.dzwiek");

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
                ?? (Night ? seasons.FirstOrDefault(s => _results.GetValueOrDefault(s.Key)?.Content != s.Content && _later.GetValueOrDefault(s.Key) < DateTime.UtcNow) : null);
            _working = season == null ? null : $"{season.Series}, sezon {season.Number}";
        }
        try
        {
            if (season == null) { Clean(seasons); return false; }
            if (season.Episodes.FirstOrDefault(e => !File.Exists(PrintFile(e))) is { } next)
            {
                uint[] print = [];
                try
                {
                    var length = next.Duration is { TotalSeconds: > 60 } all && all * 0.4 < Part ? all * 0.4 : Part;
                    print = Sound.Print(await Kinora.ReadAudioAsync(next.Id, TimeSpan.Zero, length, Sound.Rate, stop));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The disk may only be away for a while. A file that is there and fails again has no usable sound.
                    var again = _failures[next.Id] = _failures.GetValueOrDefault(next.Id) + 1;
                    if (again < 2 || !File.Exists(next.Path))
                    {
                        lock (_lock) { _later[season.Key] = DateTime.UtcNow.AddHours(6); _now.Remove(season.Key); }
                        await Kinora.LogAsync("Nie odczytano dźwięku odcinka", $"{season.Series} S{season.Number:00}E{next.Episode:00}: {e.Message}", warning: true);
                        return true;
                    }
                }
                var bytes = new byte[print.Length * 4];
                Buffer.BlockCopy(print, 0, bytes, 0, bytes.Length);
                await File.WriteAllBytesAsync(PrintFile(next) + ".part", bytes, stop);
                File.Move(PrintFile(next) + ".part", PrintFile(next), true);
                return true;
            }
            await CompareAsync(season, stop);
            return true;
        }
        finally { lock (_lock) _working = null; }
    }

    async Task CompareAsync(Season season, CancellationToken stop)
    {
        var prints = new List<uint[]>();
        foreach (var e in season.Episodes)
        {
            var bytes = await File.ReadAllBytesAsync(PrintFile(e), stop);
            var print = new uint[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, print, 0, print.Length * 4);
            prints.Add(print);
        }
        var intros = await Task.Run(() => Sound.Intros(prints, stop), stop);
        for (var i = 0; i < intros.Length; i++)
            await Kinora.SetIntroAsync(season.Episodes[i].Id, intros[i] is { } x ? TimeSpan.FromSeconds(x.Start) : null, intros[i] is { } y ? TimeSpan.FromSeconds(y.End) : null);
        var found = intros.OfType<(double Start, double End)>().ToList();
        string state;
        lock (_lock)
        {
            _results[season.Key] = new(season.Content, found.Count, found.Count == 0 ? 0 : found.Min(x => x.End - x.Start), found.Count == 0 ? 0 : found.Max(x => x.End - x.Start));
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
        var used = seasons.SelectMany(s => s.Episodes).Select(PrintFile).ToHashSet();
        foreach (var file in Directory.GetFiles(Kinora.DataFolder, "*.dzwiek")) if (!used.Contains(file)) File.Delete(file);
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
            var ready = seasons.Count(s => _results.GetValueOrDefault(s.Key)?.Content == s.Content);
            var state = _now.Count > 0 || Night ? watching ? "Czekam, bo ktoś ogląda film." : _working != null ? "Pracuję: " + H(_working) : ready == seasons.Count ? "Wszystko sprawdzone." : "Zaraz zacznę." : $"Zacznę o {_from}:00.";
            html.Append($"<div class=\"card pad\"{(_now.Count > 0 ? " data-refresh=\"5\"" : "")}><p><strong>Sprawdzone sezony: {ready} z {seasons.Count}</strong></p><p class=\"muted\">{state}</p>{(_now.Count > 0 ? "<button class=\"pill\" data-action=\"stop\">Przerwij</button>" : "")}</div>");
            if (seasons.Count == 0) return html.Append("<p class=\"card pad muted\">Nie ma sezonu z co najmniej dwoma odcinkami.</p>").ToString();
            html.Append("<div class=\"card pad\"><table class=\"t\"><thead><tr><th>Serial</th><th>Sezon</th><th>Czołówka</th><th></th></tr></thead><tbody>");
            foreach (var s in seasons)
            {
                var r = _results.GetValueOrDefault(s.Key);
                var read = s.Episodes.Count(e => File.Exists(PrintFile(e)));
                var text = r == null || r.Content != s.Content ? read == 0 ? "<span class=\"muted\">Czeka</span>" : $"<span class=\"muted\">Przeczytane odcinki: {read} z {s.Episodes.Count}</span>"
                    : r.Found == 0 ? "Nie znaleziono" : $"{r.Found} z {s.Episodes.Count} odcinków, {(Time(r.From) == Time(r.To) ? Time(r.From) : Time(r.From) + "–" + Time(r.To))}";
                html.Append($"<tr><th scope=\"row\">{H(s.Series)}</th><td>{s.Number}</td><td>{text}</td><td>{(_now.Contains(s.Key) ? "<span class=\"accent\">W kolejce</span>" : $"<button class=\"pill\" data-action=\"teraz-{Code(s)}\">Sprawdź teraz</button>")}</td></tr>");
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
    const double Step = (double)Hop / Rate, Limit = 0.36, Shortest = 15, Longest = 150;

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

    /// <summary>The longest common part of two episodes: its place in each and the length, in steps. Two copies of one episode have no intro to find.</summary>
    static (int A, int B, int Length)? Common(uint[] a, uint[] b)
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
                if (first >= 0 && last == i && last - first + 1 > most) { most = last - first + 1; best = (first - Window / 2, first - Window / 2 - shift, most); }
            }
        }
        return best is { } x && x.Length * Step <= Longest && x.Length < 0.6 * Math.Min(a.Length, b.Length) ? best : null;
        static int Miss(uint x, uint y) => x == 0 || y == 0 ? 16 : BitOperations.PopCount(x ^ y);
    }

    /// <summary>An intro has to repeat in two other episodes; in a season of two, in the other one.</summary>
    public static (double Start, double End)?[] Intros(List<uint[]> prints, CancellationToken stop)
    {
        var found = prints.Select(_ => new List<(int Start, int End)>()).ToArray();
        for (var i = 0; i < prints.Count; i++)
            for (var j = i + 1; j < prints.Count && j <= i + 4; j++)
            {
                stop.ThrowIfCancellationRequested();
                if (Common(prints[i], prints[j]) is not { } x) continue;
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
