// Plugin Kinory: raz w tygodniu podsumowanie na Discord lub Telegram.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Text.Json;
using System.Text.RegularExpressions;

[Plugin("Podsumowanie tygodnia", "1.0", Author = "gekomod", Description = "Raz w tygodniu pisze na Discord lub Telegram, co doszło i co oglądano.")]
[Setting("webhook", "Discord: adres webhooka", Kind = SettingKind.Secret, Help = "Ustawienia kanału → Integracje → Webhooki. Zostaw puste, jeśli używasz tylko Telegrama.")]
[Setting("token", "Telegram: token bota", Kind = SettingKind.Secret, Help = "Dostaniesz go od @BotFather. Zostaw puste, jeśli używasz tylko Discorda.")]
[Setting("chat", "Telegram: ID czatu", Help = "Numer czatu albo @nazwa kanału.")]
[Setting("day", "Dzień tygodnia", Kind = SettingKind.Number, Default = "7", Help = "1 to poniedziałek, 7 to niedziela.")]
[Setting("hour", "Godzina", Kind = SettingKind.Number, Default = "18", Help = "Od 0 do 23, według zegara serwera.")]
[Setting("watched", "Pokaż, kto co oglądał", Kind = SettingKind.Switch, Default = "true")]
public class WeeklyPlugin : KinoraPlugin
{
    const string Telegram = "https://api.telegram.org";
    sealed record Play(DateTime Time, string User, string Title);
    sealed record New(DateTime Time, bool Film, string Title);
    /// <summary>Sent: until when each address has its summaries.</summary>
    sealed record Memory(Dictionary<string, DateTime> Sent, List<Play> Plays, List<New> Added);

    Memory _memory = new([], [], []);
    readonly Dictionary<string, DateTime> _retry = [];
    int _day, _hour;
    string StateFile => Path.Combine(Kinora.DataFolder, "tydzien.json");

    public override TimeSpan? Every => TimeSpan.FromMinutes(1);

    public override Task StartAsync(CancellationToken stop)
    {
        if (!int.TryParse(Kinora.Setting("day"), out _day) || _day is < 1 or > 7) throw new Exception("Dzień tygodnia to liczba od 1 do 7.");
        if (!int.TryParse(Kinora.Setting("hour"), out _hour) || _hour is < 0 or > 23) throw new Exception("Godzina to liczba od 0 do 23.");
        var (webhook, token) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim());
        if (webhook != "" && !webhook.StartsWith("https://")) throw new Exception("Adres webhooka musi zaczynać się od https://.");
        if (token != "" && !Regex.IsMatch(token, @"^\d+:[\w-]+$")) throw new Exception("Token bota ma postać 123456:ABC-DEF. Skopiuj go w całości od @BotFather.");
        try { _memory = JsonSerializer.Deserialize<Memory>(File.ReadAllText(StateFile)) ?? _memory; } catch (Exception e) when (e is IOException or JsonException) { /* first start */ }
        return Task.CompletedTask;
    }

    /// <summary>MediaItem.Added is the date of the file, which can be years old, so new items are noted when they come.</summary>
    public override Task OnMediaAddedAsync(IReadOnlyList<MediaItem> added, CancellationToken stop)
    {
        _memory.Added.AddRange(added.Select(m => new New(DateTime.UtcNow, m.Type == "movie", m.Type == "movie" ? Name(m) : m.SeriesTitle ?? m.Title)));
        return SaveAsync(stop);
    }

    public override Task OnPlaybackStartedAsync(Playback p, CancellationToken stop)
    {
        _memory.Plays.Add(new(DateTime.UtcNow, p.User, p.Media.Type == "episode" ? p.Media.SeriesTitle ?? p.Media.Title : Name(p.Media)));
        return SaveAsync(stop);
    }

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        var due = LastDue(DateTime.Now);
        foreach (var (address, send) in Addresses())
        {
            if (_retry.TryGetValue(address, out var next) && DateTime.UtcNow < next) continue;
            var known = _memory.Sent.TryGetValue(address, out var sent);
            if (known && sent >= due.ToUniversalTime()) continue;
            // Until it works, one try an hour is enough.
            _retry[address] = DateTime.UtcNow.AddHours(1);
            if (known) await send("Podsumowanie tygodnia", Summary(due), stop);
            else await send("Podsumowanie tygodnia jest włączone", $"Pierwsze przyjdzie {due.AddDays(7):dd.MM.yyyy} o {_hour}:00.", stop);
            _memory.Sent[address] = due.ToUniversalTime();
            _retry.Remove(address);
            _memory.Plays.RemoveAll(p => p.Time < DateTime.UtcNow.AddDays(-21));
            _memory.Added.RemoveAll(a => a.Time < DateTime.UtcNow.AddDays(-21));
            await SaveAsync(stop);
        }
    }

    /// <summary>The latest passed moment at which a summary should go out.</summary>
    DateTime LastDue(DateTime now)
    {
        var due = now.Date.AddDays(_day % 7 - (int)now.DayOfWeek).AddHours(_hour);
        return due > now ? due.AddDays(-7) : due;
    }

    string Summary(DateTime due)
    {
        var (from, to) = (due.AddDays(-7).ToUniversalTime(), due.ToUniversalTime());
        var added = _memory.Added.Where(a => a.Time > from && a.Time <= to).ToList();
        var films = added.Where(a => a.Film).Select(a => a.Title).Distinct().Order().ToList();
        var series = added.Where(a => !a.Film).GroupBy(a => a.Title).OrderBy(g => g.Key).Select(g => $"{g.Key} (odcinki: {g.Count()})").ToList();
        var parts = new List<string>();
        if (films.Count > 0) parts.Add($"Nowe filmy: {films.Count}\n{List(films)}");
        if (series.Count > 0) parts.Add($"Nowe odcinki seriali\n{List(series)}");
        if (Kinora.IsOn("watched"))
        {
            var plays = _memory.Plays.Where(p => p.Time > from && p.Time <= to).GroupBy(p => p.User).OrderBy(g => g.Key).Select(g =>
            {
                var titles = g.Select(p => p.Title).Distinct().ToList();
                return $"{g.Key}: {string.Join(", ", titles.Take(8))}{(titles.Count > 8 ? $" i jeszcze {titles.Count - 8}" : "")}";
            }).ToList();
            if (plays.Count > 0) parts.Add("Oglądano\n" + List(plays));
        }
        return parts.Count == 0 ? "W tym tygodniu nic się nie działo." : string.Join("\n\n", parts);
    }

    static string List(List<string> lines) => string.Join("\n", lines.Take(12).Select(x => "• " + x)) + (lines.Count > 12 ? $"\n… i jeszcze {lines.Count - 12}" : "");
    static string Name(MediaItem m) => m.Year is { } year ? $"{m.Title} ({year})" : m.Title;
    static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
    Task SaveAsync(CancellationToken stop) => File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(_memory), stop);

    IEnumerable<(string Address, Func<string, string, CancellationToken, Task> Send)> Addresses()
    {
        var (webhook, token, chat) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim(), Kinora.Setting("chat").Trim());
        var list = new List<(string, Func<string, string, CancellationToken, Task>)>();
        if (webhook != "") list.Add(("discord", (title, text, stop) => PostAsync("Discord", webhook, new { username = Cut(Kinora.ServerName, 80), embeds = new[] { new { title, description = Cut(text, 4000) } } }, stop)));
        if (token != "" && chat != "") list.Add(("telegram", (title, text, stop) => PostAsync("Telegram", $"{Telegram}/bot{token}/sendMessage", new { chat_id = chat, text = $"{title}\n\n{Cut(text, 3900)}" }, stop)));
        return list;
    }

    async Task PostAsync(string name, string address, object body, CancellationToken stop)
    {
        using var answer = await Kinora.Http.PostAsJsonAsync(address, body, stop);
        if (!answer.IsSuccessStatusCode) throw new Exception($"{name} odpowiedział błędem {(int)answer.StatusCode}. Sprawdź ustawienia pluginu.");
    }
}
