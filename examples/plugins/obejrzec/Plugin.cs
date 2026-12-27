// Plugin Kinory: raz w tygodniu proponuje nieobejrzane filmy z biblioteki.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

[Plugin("Co obejrzeć", "1.1", Author = "gekomod", Description = "Raz w tygodniu proponuje kilka nieobejrzanych filmów z biblioteki.")]
[Setting("day", "Dzień tygodnia", Kind = SettingKind.Number, Default = "5", Help = "1 to poniedziałek, 7 to niedziela.")]
[Setting("hour", "Godzina", Kind = SettingKind.Number, Default = "18", Help = "Od 0 do 23, według zegara serwera.")]
[Setting("count", "Ile filmów", Kind = SettingKind.Number, Default = "3", Help = "Od 1 do 10.")]
[Setting("rating", "Ocena co najmniej", Kind = SettingKind.Number, Default = "6", Help = "Od 0 do 10. Przy 0 pasują też filmy bez oceny.")]
[Setting("minutes", "Najwyżej minut", Kind = SettingKind.Number, Default = "0", Help = "0 oznacza dowolną długość.")]
[Setting("user", "Dla kogo", Help = "Login konta. Puste: pomija filmy, które obejrzał ktokolwiek.")]
[Setting("webhook", "Discord: adres webhooka", Kind = SettingKind.Secret, Help = "Bez Discorda i Telegrama propozycje trafią do Dziennika.")]
[Setting("token", "Telegram: token bota", Kind = SettingKind.Secret)]
[Setting("chat", "Telegram: ID czatu", Help = "Numer czatu albo @nazwa kanału.")]
public class WhatToWatchPlugin : KinoraPlugin
{
    const string Telegram = "https://api.telegram.org";
    /// <summary>Sent: for which week each address has its films. Recent: what was proposed lately, the newest at the end.</summary>
    sealed record Memory(Dictionary<string, DateTime> Sent, List<long> Recent, DateTime Week, List<long> Picks);

    Memory _memory = new([], [], default, []);
    readonly Dictionary<string, DateTime> _retry = [];
    int _day, _hour, _count, _minutes;
    double _rating;
    string StateFile => Path.Combine(Kinora.DataFolder, "propozycje.json");

    public override TimeSpan? Every => TimeSpan.FromMinutes(1);

    public override async Task StartAsync(CancellationToken stop)
    {
        _day = Whole("day", 1, 7, "Dzień tygodnia"); _hour = Whole("hour", 0, 23, "Godzina"); _count = Whole("count", 1, 10, "Liczba filmów"); _minutes = Whole("minutes", 0, 1000, "Liczba minut");
        if (!double.TryParse(Kinora.Setting("rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out _rating) || !(_rating is >= 0 and <= 10)) throw new Exception("Ocena musi być od 0 do 10.");
        var (webhook, token) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim());
        if (webhook != "" && !webhook.StartsWith("https://")) throw new Exception("Adres webhooka musi zaczynać się od https://.");
        if (token != "" && !Regex.IsMatch(token, @"^\d+:[\w-]+$")) throw new Exception("Token bota ma postać 123456:ABC-DEF. Skopiuj go w całości od @BotFather.");
        await Kinora.GetWatchedAsync(User); // says so when there is no such account
        try { _memory = JsonSerializer.Deserialize<Memory>(File.ReadAllText(StateFile)) ?? _memory; } catch (Exception e) when (e is IOException or JsonException) { /* first start */ }
    }

    string? User => Kinora.Setting("user").Trim() is { Length: > 0 } name ? name : null;
    int Whole(string key, int from, int to, string name) => int.TryParse(Kinora.Setting(key), out var n) && n >= from && n <= to ? n : throw new Exception($"{name}: wpisz liczbę od {from} do {to}.");

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        var due = LastDue(DateTime.Now).ToUniversalTime();
        foreach (var (address, send) in Addresses())
        {
            // A new address gets its first films at once, so it is clear that it works.
            if (_memory.Sent.TryGetValue(address, out var sent) && sent >= due || _retry.TryGetValue(address, out var next) && DateTime.UtcNow < next) continue;
            _retry[address] = DateTime.UtcNow.AddHours(1); // until it works
            await send(await PickAsync(due), stop);
            _memory.Sent[address] = due;
            _retry.Remove(address);
            await SaveAsync(stop);
        }
    }

    DateTime LastDue(DateTime now)
    {
        var due = now.Date.AddDays(_day % 7 - (int)now.DayOfWeek).AddHours(_hour);
        return due > now ? due.AddDays(-7) : due;
    }

    /// <summary>The same films for every address in one week.</summary>
    async Task<List<MediaItem>> PickAsync(DateTime due)
    {
        var films = (await Kinora.GetMediaAsync()).Where(m => m.Type == "movie").ToList();
        if (_memory.Week == due && _memory.Picks.Select(id => films.FirstOrDefault(m => m.Id == id)).OfType<MediaItem>().ToList() is { Count: > 0 } same) return same;
        var watched = await Kinora.GetWatchedAsync(User);
        // A second copy of a watched film is watched too.
        var seen = films.Where(m => watched.Contains(m.Id) && m.TmdbId != null).Select(m => m.TmdbId).ToHashSet();
        var pool = films.Where(m => !watched.Contains(m.Id) && !seen.Contains(m.TmdbId) && (_rating == 0 || m.Rating >= _rating) && (_minutes == 0 || m.Duration?.TotalMinutes <= _minutes))
            .GroupBy(m => m.TmdbId?.ToString() ?? "x" + m.Id).Select(g => g.First()).ToList();
        // Films not proposed lately go first; when they run out, the oldest proposals come back.
        var picks = pool.OrderBy(m => _memory.Recent.LastIndexOf(m.Id)).ThenBy(_ => Random.Shared.Next()).Take(_count).ToList();
        var recent = _memory.Recent.Except(picks.Select(m => m.Id)).Concat(picks.Select(m => m.Id)).TakeLast(100).ToList();
        _memory = _memory with { Week = due, Picks = picks.Select(m => m.Id).ToList(), Recent = recent };
        return picks;
    }

    const string Title = "Co dziś obejrzeć?", Nothing = "Żaden nieobejrzany film nie pasuje do ustawień pluginu.";
    static string Name(MediaItem m) => m.Year is { } year ? $"{m.Title} ({year})" : m.Title;
    static string Facts(MediaItem m) => string.Join(" · ", new[] { m.Rating is > 0 and var r ? "ocena " + r.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') : null, m.Duration is { } d ? $"{(int)d.TotalMinutes} min" : null, m.Genres.Length > 0 ? string.Join(", ", m.Genres.Take(3)) : null }.OfType<string>());
    static string Cut(string? text, int length) => text == null || length <= 0 ? "" : text.Length <= length ? text : text[..(length - 1)] + "…";
    static string List(List<MediaItem> films, int overview) => films.Count == 0 ? Nothing : string.Join(overview > 0 ? "\n\n" : "\n", films.Select(m => $"• {Name(m)}, {Facts(m)}\n{Cut(m.Overview, overview)}".TrimEnd(' ', ',', '\n')));
    Task SaveAsync(CancellationToken stop) => File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(_memory), stop);

    IEnumerable<(string Address, Func<List<MediaItem>, CancellationToken, Task> Send)> Addresses()
    {
        var (webhook, token, chat) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim(), Kinora.Setting("chat").Trim());
        var list = new List<(string, Func<List<MediaItem>, CancellationToken, Task>)>();
        if (webhook != "") list.Add(("discord", (films, stop) => PostAsync("Discord", webhook, new
        {
            username = Cut(Kinora.ServerName, 80), content = films.Count == 0 ? Nothing : Title,
            embeds = films.Select(m => new { title = Cut(Name(m), 250), description = $"{Facts(m)}\n{Cut(m.Overview, 300)}".Trim(), thumbnail = m.Poster?.StartsWith("https://") == true ? new { url = m.Poster } : null })
        }, stop)));
        if (token != "" && chat != "") list.Add(("telegram", (films, stop) => PostAsync("Telegram", $"{Telegram}/bot{token}/sendMessage", new { chat_id = chat, text = Cut($"{Title}\n\n{List(films, 250)}", 4000) }, stop)));
        if (list.Count == 0) list.Add(("log", (films, _) => Kinora.LogAsync(Title, "\n" + List(films, 0))));
        return list;
    }

    async Task PostAsync(string name, string address, object body, CancellationToken stop)
    {
        using var answer = await Kinora.Http.PostAsJsonAsync(address, body, stop);
        if (!answer.IsSuccessStatusCode) throw new Exception($"{name} odpowiedział błędem {(int)answer.StatusCode}. Sprawdź ustawienia pluginu.");
    }
}
