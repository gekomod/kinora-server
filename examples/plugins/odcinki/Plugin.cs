// Plugin Kinory: których odcinków brakuje w serialach z biblioteki.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

[Plugin("Brakujące odcinki", "1.0", Author = "gekomod", Description = "Raz dziennie porównuje seriale z TMDB i pisze, których odcinków brakuje.")]
[Setting("seasons", "Zgłaszaj też całe brakujące sezony", Kind = SettingKind.Switch, Default = "true")]
[Setting("days", "Ile dni po premierze", Kind = SettingKind.Number, Default = "7", Help = "Odcinek wyemitowany później nie jest jeszcze uznany za brakujący.")]
[Setting("webhook", "Discord: adres webhooka", Kind = SettingKind.Secret, Help = "Nieobowiązkowe. Pełna lista zawsze jest w Dzienniku.")]
[Setting("token", "Telegram: token bota", Kind = SettingKind.Secret, Help = "Nieobowiązkowe.")]
[Setting("chat", "Telegram: ID czatu", Help = "Numer czatu albo @nazwa kanału.")]
public class MissingEpisodesPlugin : KinoraPlugin
{
    const string Telegram = "https://api.telegram.org";
    /// <summary>Episode 0 stands for the whole season.</summary>
    sealed record Gap(int Show, string Title, int Season, int Episode, int Count)
    {
        public string Key => $"{Show}|{Season}|{Episode}";
    }

    int _days;
    DateTime _next;
    string StateFile => Path.Combine(Kinora.DataFolder, "zgloszone.json");

    public override TimeSpan? Every => TimeSpan.FromMinutes(1);

    public override Task StartAsync(CancellationToken stop)
    {
        if (!int.TryParse(Kinora.Setting("days"), out _days) || _days is < 0 or > 365) throw new Exception("Liczba dni po premierze musi być od 0 do 365.");
        var (webhook, token) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim());
        if (webhook != "" && !webhook.StartsWith("https://")) throw new Exception("Adres webhooka musi zaczynać się od https://.");
        if (token != "" && !Regex.IsMatch(token, @"^\d+:[\w-]+$")) throw new Exception("Token bota ma postać 123456:ABC-DEF. Skopiuj go w całości od @BotFather.");
        return Task.CompletedTask;
    }

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        if (DateTime.UtcNow < _next) return;
        _next = DateTime.UtcNow.AddHours(1); // after a failure
        var gaps = await FindAsync(stop);
        var reported = Load();
        var now = gaps.Select(g => g.Key).ToHashSet();
        Exception? failure = null;
        foreach (var (address, send) in Addresses())
        {
            var old = reported.GetValueOrDefault(address) ?? [];
            var fresh = gaps.Where(g => !old.Contains(g.Key)).ToList();
            // The log gets the full list, a message only what is new.
            try { if (fresh.Count > 0) await send(old.Count == 0 || address == "log" ? "Brakujące odcinki" : "Nowe brakujące odcinki", Text(address == "log" ? gaps : fresh), stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { failure = e; continue; } // the other address still gets its message
            reported[address] = now;
            await File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(reported), stop);
        }
        if (failure != null) throw failure;
        _next = DateTime.UtcNow.AddDays(1);
    }

    async Task<List<Gap>> FindAsync(CancellationToken stop)
    {
        var gaps = new List<Gap>();
        var shows = (await Kinora.GetMediaAsync()).Where(m => m is { Type: "episode", TmdbId: not null, Season: > 0, Episode: not null }).GroupBy(m => m.TmdbId!.Value);
        foreach (var show in shows)
        {
            stop.ThrowIfCancellationRequested();
            if (await Kinora.TmdbAsync($"tv/{show.Key}", stop) is not { } info) continue;
            if (!info.TryGetProperty("last_episode_to_air", out var last) || last.ValueKind != JsonValueKind.Object) continue;
            var (lastSeason, lastEpisode) = (last.GetProperty("season_number").GetInt32(), last.GetProperty("episode_number").GetInt32());
            var have = show.GroupBy(m => m.Season!.Value).ToDictionary(g => g.Key, g => g.SelectMany(Numbers).ToHashSet());
            var (found, otherNumbers) = (new List<Gap>(), false);
            foreach (var season in info.GetProperty("seasons").EnumerateArray())
            {
                var (number, count) = (season.GetProperty("season_number").GetInt32(), season.GetProperty("episode_count").GetInt32());
                if (number < 1 || number > lastSeason || count == 0) continue;
                var mine = have.GetValueOrDefault(number);
                if (mine == null && number < lastSeason) { found.Add(new(show.Key, show.First().SeriesTitle ?? "?", number, 0, count)); continue; }
                var aired = number == lastSeason ? lastEpisode : count;
                if (mine != null && mine.Count == aired && mine.Min() == 1 && mine.Max() == aired) continue;
                // Some seasons do not start at episode 1, so the real list decides.
                if (await Kinora.TmdbAsync($"tv/{show.Key}/season/{number}", stop) is not { } details) continue;
                var episodes = details.GetProperty("episodes").EnumerateArray().Select(e => (Number: e.GetProperty("episode_number").GetInt32(), Date: Date(e))).ToList();
                if (episodes.Count == 0) continue;
                if (mine != null && mine.Max() > episodes.Max(e => e.Number)) { otherNumbers = true; break; }
                var due = episodes.Where(e => e.Date is { } d && d <= DateTime.UtcNow.Date.AddDays(-_days)).Select(e => e.Number).ToList();
                if (mine == null) { if (due.Count > 0) found.Add(new(show.Key, show.First().SeriesTitle ?? "?", number, 0, due.Count)); }
                else found.AddRange(due.Where(n => !mine.Contains(n)).Select(n => new Gap(show.Key, show.First().SeriesTitle ?? "?", number, n, 1)));
            }
            // Files numbered in another way than TMDB, for example 1–500 without seasons: every answer would be wrong.
            if (!otherNumbers) gaps.AddRange(found.Where(g => g.Episode > 0 || Kinora.IsOn("seasons")));
        }
        return gaps.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Show).ThenBy(g => g.Season).ThenBy(g => g.Episode).ToList();
    }

    static DateTime? Date(JsonElement e) => e.TryGetProperty("air_date", out var d) && d.ValueKind == JsonValueKind.String && DateTime.TryParse(d.GetString(), CultureInfo.InvariantCulture, out var date) ? date : null;

    /// <summary>One file can hold several episodes: S01E01-E03 or S01E01E02.</summary>
    static IEnumerable<int> Numbers(MediaItem m)
    {
        var (first, last) = (m.Episode!.Value, m.Episode!.Value);
        var name = Regex.Match(Path.GetFileNameWithoutExtension(m.Path), @"(?i)S\d{1,2}[ ._-]*E(\d{1,3})(?:[ ._-]*E(\d{1,3})|-(\d{1,3}))+(?![\dpi])");
        if (name.Success && int.Parse(name.Groups[1].Value) == first)
            last = name.Groups[2].Captures.Concat(name.Groups[3].Captures).Max(c => int.Parse(c.Value));
        return last > first && last - first <= 10 ? Enumerable.Range(first, last - first + 1) : [first];
    }

    static string Text(List<Gap> gaps) => string.Join("\n", gaps.GroupBy(g => g.Show).Select(show => $"• {show.First().Title}: " + string.Join(", ", show.GroupBy(g => g.Season).Select(s =>
        s.First() is { Episode: 0 } whole ? $"cały sezon {s.Key} (odcinki: {whole.Count})" : $"S{s.Key:00} " + Ranges(s.Select(g => g.Episode).ToList())))));

    static string Ranges(List<int> numbers)
    {
        var parts = new List<string>();
        for (var i = 0; i < numbers.Count;)
        {
            var j = i;
            while (j + 1 < numbers.Count && numbers[j + 1] == numbers[j] + 1) j++;
            parts.Add(i == j ? $"E{numbers[i]:00}" : $"E{numbers[i]:00}–E{numbers[j]:00}");
            i = j + 1;
        }
        return string.Join(" ", parts);
    }

    Dictionary<string, HashSet<string>> Load() { try { return JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(File.ReadAllText(StateFile)) ?? []; } catch (Exception e) when (e is IOException or JsonException) { return []; } }
    static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    IEnumerable<(string Address, Func<string, string, CancellationToken, Task> Send)> Addresses()
    {
        var (webhook, token, chat) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim(), Kinora.Setting("chat").Trim());
        var list = new List<(string, Func<string, string, CancellationToken, Task>)> { ("log", (title, text, _) => Kinora.LogAsync(title, "\n" + text)) };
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
