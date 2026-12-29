// Plugin Kinory: których odcinków brakuje w serialach z biblioteki.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

[Plugin("Brakujące odcinki", "1.1", Author = "gekomod", Description = "Raz dziennie porównuje seriale z TMDB i pokazuje, których odcinków brakuje. Z pluginem „Sonarr” od razu je pobierzesz.")]
[Setting("seasons", "Zgłaszaj też całe brakujące sezony", Kind = SettingKind.Switch, Default = "true")]
[Setting("days", "Ile dni po premierze", Kind = SettingKind.Number, Default = "7", Help = "Odcinek wyemitowany później nie jest jeszcze uznany za brakujący.")]
[Setting("webhook", "Discord: adres webhooka", Kind = SettingKind.Secret, Help = "Nieobowiązkowe. Pełna lista zawsze jest w Dzienniku.")]
[Setting("token", "Telegram: token bota", Kind = SettingKind.Secret, Help = "Nieobowiązkowe.")]
[Setting("chat", "Telegram: ID czatu", Help = "Numer czatu albo @nazwa kanału.")]
public class MissingEpisodesPlugin : KinoraPlugin
{
    const string Telegram = "https://api.telegram.org";
    /// <summary>Episode 0 stands for the whole season.</summary>
    sealed record Gap(int Show, string Title, int Season, int Episode, int Count, string? Name = null)
    {
        public string Key => $"{Show}|{Season}|{Episode}";
    }

    sealed record Check(DateTime At, List<Gap> Gaps);

    int _days;
    DateTime _next;
    volatile Check? _last;
    volatile bool _now, _checking;
    volatile string? _problem;
    string CheckFile => Path.Combine(Kinora.DataFolder, "braki.json");
    string StateFile => Path.Combine(Kinora.DataFolder, "zgloszone.json");

    public override TimeSpan? Every => TimeSpan.FromSeconds(10); // only looks at the clock

    public override Task StartAsync(CancellationToken stop)
    {
        if (!int.TryParse(Kinora.Setting("days"), out _days) || _days is < 0 or > 365) throw new Exception("Liczba dni po premierze musi być od 0 do 365.");
        var (webhook, token) = (Kinora.Setting("webhook").Trim(), Kinora.Setting("token").Trim());
        if (webhook != "" && !webhook.StartsWith("https://")) throw new Exception("Adres webhooka musi zaczynać się od https://.");
        if (token != "" && !Regex.IsMatch(token, @"^\d+:[\w-]+$")) throw new Exception("Token bota ma postać 123456:ABC-DEF. Skopiuj go w całości od @BotFather.");
        try { _last = JsonSerializer.Deserialize<Check>(File.ReadAllText(CheckFile)); } catch (Exception e) when (e is IOException or JsonException) { /* the first check comes in a moment */ }
        return Task.CompletedTask;
    }

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        if (DateTime.UtcNow < _next && !_now) return;
        (_checking, _now, _problem) = (true, false, null);
        try { await CheckAsync(stop); }
        catch (Exception e) when (!stop.IsCancellationRequested) { _problem = e.Message; throw; }
        finally { _checking = false; }
    }

    async Task CheckAsync(CancellationToken stop)
    {
        _next = DateTime.UtcNow.AddHours(1); // after a failure
        var gaps = await FindAsync(stop);
        _last = new(DateTime.UtcNow, gaps);
        await File.WriteAllTextAsync(CheckFile, JsonSerializer.Serialize(_last), stop);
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
                var episodes = details.GetProperty("episodes").EnumerateArray().Select(e => (Number: e.GetProperty("episode_number").GetInt32(), Date: Date(e), Name: e.TryGetProperty("name", out var n) ? n.GetString() : null)).ToList();
                if (episodes.Count == 0) continue;
                if (mine != null && mine.Max() > episodes.Max(e => e.Number)) { otherNumbers = true; break; }
                var due = episodes.Where(e => e.Date is { } d && d <= DateTime.UtcNow.Date.AddDays(-_days)).ToList();
                if (mine == null) { if (due.Count > 0) found.Add(new(show.Key, show.First().SeriesTitle ?? "?", number, 0, due.Count)); }
                else found.AddRange(due.Where(e => !mine.Contains(e.Number)).Select(e => new Gap(show.Key, show.First().SeriesTitle ?? "?", number, e.Number, 1, e.Name)));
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

    // --- the page ---
    const int ShowsOnPage = 20, RowsOfShow = 15;
    /// <summary>What was asked of Sonarr: being sent, sent, or failed with a reason.</summary>
    sealed record Order(string State, DateTime At, string Text = "");
    sealed record Download(int Show, int Season, int Episode, string Text, bool Trouble);
    sealed record SonarrState(int[] Shows, Download[] Queue);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan Searching = TimeSpan.FromMinutes(10);
    readonly Dictionary<string, Order> _orders = [];
    readonly SemaphoreSlim _sending = new(1, 1);
    readonly CancellationTokenSource _end = new();
    int _page;

    public override Task StopAsync() { _end.Cancel(); return Task.CompletedTask; }

    /// <summary>The last check without what has come to the library since.</summary>
    async Task<List<Gap>> MissingAsync()
    {
        var have = (await Kinora.GetMediaAsync()).Where(m => m is { Type: "episode", TmdbId: not null, Season: not null, Episode: not null })
            .SelectMany(m => Numbers(m).Append(0).Select(n => (m.TmdbId!.Value, m.Season!.Value, n))).ToHashSet();
        return _last?.Gaps.Where(g => !have.Contains((g.Show, g.Season, g.Episode))).ToList() ?? [];
    }

    void Send(List<Gap> gaps)
    {
        lock (_orders) { gaps = gaps.Where(g => _orders.GetValueOrDefault(g.Key)?.State != "sending").ToList(); foreach (var g in gaps) _orders[g.Key] = new("sending", DateTime.UtcNow); }
        if (gaps.Count == 0) return;
        // A show that is new to Sonarr takes up to a minute, longer than a page may wait.
        _ = Task.Run(async () =>
        {
            Order result;
            try
            {
                await _sending.WaitAsync(_end.Token);
                try
                {
                    var question = new { action = "get", show = gaps[0].Show, title = gaps[0].Title, episodes = gaps.Select(g => new { g.Season, g.Episode }) };
                    result = await Kinora.AskPluginAsync("sonarr", JsonSerializer.Serialize(question, Json), _end.Token) is "ok" ? new("sent", DateTime.UtcNow) : new("failed", DateTime.UtcNow, "Plugin Sonarr nie działa.");
                }
                finally { _sending.Release(); }
            }
            catch (Exception e) { result = new("failed", DateTime.UtcNow, e.Message); }
            lock (_orders) foreach (var g in gaps) _orders[g.Key] = result;
        });
    }

    public override async Task<string> PageAsync(PageRequest request, CancellationToken stop)
    {
        static string H(string? text) => WebUtility.HtmlEncode(text ?? "");
        var gaps = await MissingAsync();
        if (request.Action == "sprawdz") _now = true;

        SonarrState? sonarr = null;
        string? trouble = null;
        try
        {
            if (await Kinora.AskPluginAsync("sonarr", "{\"action\":\"status\"}", stop) is { } answer) sonarr = JsonSerializer.Deserialize<SonarrState>(answer, Json);
            else trouble = "Do poprawnego działania wgraj i włącz plugin „Sonarr” (Pluginy → Dodaj plugin). Bez niego zobaczysz listę, ale nie pobierzesz odcinków.";
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { trouble = "Nie można teraz pobierać odcinków. " + e.Message; }

        var downloads = (sonarr?.Queue ?? []).ToLookup(q => (q.Show, q.Season));
        List<Download> Queued(Gap g) => downloads[(g.Show, g.Season)].Where(q => g.Episode == 0 || q.Episode == g.Episode).ToList();
        Order? Ordered(Gap g) { lock (_orders) return _orders.GetValueOrDefault(g.Key); }
        // Nothing to click while Sonarr is already looking for it or downloading it.
        bool Free(Gap g) => Queued(g) is { Count: > 0 } q ? q.Any(d => d.Trouble) : Ordered(g) is not { } o || o.State == "failed" || o.State == "sent" && DateTime.UtcNow - o.At > Searching;

        if (sonarr != null && request.Action.StartsWith("pobierz|")) Send(gaps.Where(g => (g.Key == request.Action[8..] || g.Show.ToString() == request.Action[8..]) && Free(g)).ToList());

        var shows = gaps.GroupBy(g => g.Show).ToList();
        var pages = Math.Max(1, (shows.Count + ShowsOnPage - 1) / ShowsOnPage);
        if (request.Action == "dalej") _page++;
        if (request.Action == "wstecz") _page--;
        _page = Math.Clamp(_page, 0, pages - 1);

        bool sending, waiting;
        lock (_orders) (sending, waiting) = (_orders.Values.Any(o => o.State == "sending"), _orders.Values.Any(o => o.State == "sent" && DateTime.UtcNow - o.At < Searching));
        var busy = _checking || _now;
        var refresh = busy || sending ? 5 : sonarr != null && (waiting || sonarr.Queue.Length > 0) ? 30 : 0;
        var html = new StringBuilder("<div class=\"stack\">");
        if (trouble != null) html.Append($"<div class=\"card pad\"><p class=\"err\">{H(trouble)}</p></div>");
        html.Append($"<div class=\"card pad\"{(refresh > 0 ? $" data-refresh=\"{refresh}\"" : "")}><p><strong>{(_last == null ? "Lista powstaje po pierwszym sprawdzeniu." : gaps.Count == 0 ? "Niczego nie brakuje." : $"Brakujące odcinki: {gaps.Sum(g => g.Count)}, seriale: {shows.Count}")}</strong></p>");
        html.Append($"<p class=\"muted\">{(busy ? "Sprawdzam seriale w TMDB…" : _last is { } last ? $"Sprawdzono {last.At.ToLocalTime():dd.MM.yyyy HH:mm}." : "")}</p>");
        if (_problem is { } problem) html.Append($"<p class=\"err\">Sprawdzanie nie powiodło się: {H(problem)}</p>");
        html.Append(busy ? "</div>" : "<button class=\"pill\" data-action=\"sprawdz\">Sprawdź teraz</button></div>");

        foreach (var show in shows.Skip(_page * ShowsOnPage).Take(ShowsOnPage))
        {
            var free = sonarr == null ? 0 : show.Count(Free);
            html.Append($"<div class=\"card pad\"><div class=\"row between\"><h3>{H(show.First().Title)}</h3>{(free > 1 ? $"<button class=\"pill main\" data-action=\"pobierz|{show.Key}\">Dodaj wszystkie do pobrania</button>" : "")}</div>");
            if (sonarr != null && !sonarr.Shows.Contains(show.Key)) html.Append("<p class=\"muted small\">Tego serialu nie ma jeszcze w Sonarrze. Plugin go doda, ale pobierze tylko wybrane odcinki.</p>");
            html.Append("<table class=\"t\" style=\"table-layout:fixed\"><colgroup><col style=\"width:17%\"><col style=\"width:30%\"><col style=\"width:29%\"><col></colgroup><tbody>");
            foreach (var g in show.Take(RowsOfShow))
            {
                var (queue, order) = (Queued(g), Ordered(g));
                var state = queue.Count > 0 ? $"<span class=\"{(queue.Any(q => q.Trouble) ? "err" : "accent")}\">{(g.Episode > 0 ? H((queue.Find(q => q.Trouble) ?? queue[0]).Text) : queue.Find(q => q.Trouble) is { } bad ? H(bad.Text) : $"Sonarr pobiera odcinki: {queue.Count} z {g.Count}")}</span>"
                    : order == null ? "" : order.State == "sending" ? "<span class=\"accent\">Wysyłam do Sonarra…</span>" : order.State == "failed" ? $"<span class=\"err\">{H(order.Text)}</span>"
                    : DateTime.UtcNow - order.At < Searching ? $"<span class=\"accent\">Sonarr szuka od {order.At.ToLocalTime():HH:mm}</span>" : "<span class=\"muted\">Sonarr na razie nic nie znalazł</span>";
                var button = sonarr != null && Free(g) ? $"<button class=\"pill\" data-action=\"pobierz|{g.Key}\">{(order != null || queue.Count > 0 ? "Szukaj ponownie" : "Dodaj do pobrania")}</button>" : "";
                html.Append($"<tr><th scope=\"row\">{(g.Episode == 0 ? $"Cały sezon {g.Season}" : $"S{g.Season:00}E{g.Episode:00}")}</th><td>{(g.Episode == 0 ? $"odcinki: {g.Count}" : H(g.Name))}</td><td>{state}</td><td style=\"text-align:right\">{button}</td></tr>");
            }
            html.Append("</tbody></table>");
            if (show.Count() > RowsOfShow) html.Append($"<p class=\"muted small\">Dalsze pozycje: {show.Count() - RowsOfShow}.{(free > 1 ? " „Dodaj wszystkie do pobrania” obejmuje też je." : "")}</p>");
            html.Append("</div>");
        }
        if (pages > 1) html.Append($"<div class=\"row\">{(_page > 0 ? "<button class=\"pill\" data-action=\"wstecz\">Wstecz</button>" : "")}<span class=\"muted\">Strona {_page + 1} z {pages}</span>{(_page < pages - 1 ? "<button class=\"pill\" data-action=\"dalej\">Dalej</button>" : "")}</div>");
        return html.Append("</div>").ToString();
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
