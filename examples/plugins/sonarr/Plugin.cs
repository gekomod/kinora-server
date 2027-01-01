// Plugin Kinory: serial z prośby, przy której administrator kliknął „Dodam”, trafia do Sonarra, a ten szuka odcinków i je pobiera.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Text.Json;

[Plugin("Sonarr", "1.2", Author = "gekomod", Description = "Po kliknięciu „Dodam” przy prośbie wysyła serial do Sonarra, który szuka wszystkich odcinków i je pobiera. Filmy obsługuje plugin „Radarr”.")]
[Setting("url", "Adres Sonarra", Help = "Na przykład http://192.168.1.10:8989. Gdy Kinora działa w Dockerze, „localhost” oznacza jej kontener, więc wpisz adres komputera.")]
[Setting("key", "Klucz API", Kind = SettingKind.Secret, Help = "Sonarr: Settings → General → API Key.")]
[Setting("folder", "Folder na seriale", Kind = SettingKind.Choice, Help = "Lista z Sonarra: Settings → Media Management → Root Folders. Kinora musi mieć ten sam folder w bibliotece.")]
[Setting("profile", "Profil jakości", Kind = SettingKind.Choice, Help = "W jakiej jakości pobierać. Lista z Sonarra: Settings → Profiles.")]
public class SonarrPlugin : KinoraPlugin
{
    sealed record Show(int TmdbId, string Title, int? Year) { public string Name => Year is { } year ? $"{Title} ({year})" : Title; }
    /// <summary>The series waits: Sonarr does not answer, or the address or key must be corrected (Settings).</summary>
    sealed class Unavailable(string message, bool settings = false) : Exception(message) { public bool Settings => settings; }
    /// <summary>Sonarr answered that it will not do it.</summary>
    sealed class Refused(string message) : Exception(message);

    List<Show> _waiting = [];
    string WaitingFile => Path.Combine(Kinora.DataFolder, "waiting.json");
    string KnownFile => Path.Combine(Kinora.DataFolder, "address.txt");
    string Address => Kinora.Setting("url").Trim().TrimEnd('/');

    /// <summary>Only for series that could not be sent. Without them it asks nobody.</summary>
    public override TimeSpan? Every => TimeSpan.FromMinutes(5);

    void CheckAddress()
    {
        if (Address == "" || Kinora.Setting("key").Trim() == "") throw new Exception("Wpisz adres Sonarra i klucz API.");
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new Exception("Adres Sonarra ma postać http://192.168.1.10:8989.");
    }

    /// <summary>Lists for the settings form.</summary>
    public override async Task<IReadOnlyList<string>> ChoicesAsync(string key, CancellationToken stop)
    {
        CheckAddress();
        return key == "folder" ? await FoldersAsync(stop) : (await ProfilesAsync(stop)).ConvertAll(p => p.Name);
    }

    public override async Task StartAsync(CancellationToken stop)
    {
        CheckAddress();
        try { if (File.Exists(WaitingFile)) _waiting = JsonSerializer.Deserialize<List<Show>>(await File.ReadAllTextAsync(WaitingFile, stop)) ?? []; }
        catch (JsonException) { /* cut off by a power failure */ }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(25)); // the server waits 30
        try
        {
            await TargetAsync(stop);
            await File.WriteAllTextAsync(KnownFile, Address, stop);
        }
        // Sonarr that worked before may just be starting together with Kinora. A new address that does not answer is a mistake.
        catch (Unavailable e) when (!e.Settings && File.Exists(KnownFile) && File.ReadAllText(KnownFile) == Address)
        {
            await Kinora.LogAsync("Sonarr nie odpowiada", $"{e.Message} Seriale z próśb poczekają.", true);
            return;
        }
        catch (Exception e) when (e is Unavailable or Refused) { throw new Exception(e.Message); } // the panel shows the name of the class
        try { await SendWaitingAsync(limit.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { /* the timer sends the rest */ }
    }

    public override async Task OnTitleDecidedAsync(TitleRequest request, bool accepted, CancellationToken stop)
    {
        if (request.Type != "series") return;
        _waiting.RemoveAll(f => f.TmdbId == request.TmdbId);
        if (accepted) _waiting.Add(new(request.TmdbId, request.Title, request.Year));
        await SaveAsync(stop);
        if (accepted && await SendWaitingAsync(stop) is { } problem) await Kinora.LogAsync("Serial czeka na Sonarra", $"{request.Title}: {problem} Plugin będzie ponawiał próbę co 5 minut.", true);
    }

    public override Task OnTimerAsync(CancellationToken stop) => _waiting.Count == 0 ? Task.CompletedTask : SendWaitingAsync(stop);

    Task SaveAsync(CancellationToken stop) => File.WriteAllTextAsync(WaitingFile, JsonSerializer.Serialize(_waiting), stop);

    /// <summary>Null when nothing waits any more, otherwise why it still does.</summary>
    async Task<string?> SendWaitingAsync(CancellationToken stop)
    {
        foreach (var show in _waiting.ToList())
        {
            try { await Kinora.LogAsync("Serial z prośby", $"{show.Name}: {await SendAsync(show, stop)}"); }
            catch (Unavailable e) { return e.Message; }
            catch (Refused e) { await Kinora.LogAsync("Sonarr nie przyjął serialu", $"{show.Name}: {e.Message} Aby spróbować ponownie, przy prośbie kliknij „Odrzuć”, „Przywróć” i „Dodam”.", true); }
            _waiting.Remove(show);
            await SaveAsync(stop);
        }
        return null;
    }

    async Task<string> SendAsync(Show show, CancellationToken stop)
    {
        var tvdb = await TvdbAsync(show, stop);
        var known = await CallAsync(HttpMethod.Get, $"series?tvdbId={tvdb}", null, stop);
        if (known.ValueKind == JsonValueKind.Array && known.GetArrayLength() > 0)
        {
            var id = known[0].GetProperty("id").GetInt32();
            await CallAsync(HttpMethod.Put, "series/editor", new { seriesIds = new[] { id }, monitored = true }, stop);
            await CallAsync(HttpMethod.Post, "command", new { name = "SeriesSearch", seriesId = id }, stop);
            return "był już w Sonarrze, trwa ponowne wyszukiwanie.";
        }
        var (folder, profile) = await TargetAsync(stop);
        await CallAsync(HttpMethod.Post, "series", new
        {
            title = show.Title, year = show.Year ?? 0, tvdbId = tvdb, qualityProfileId = profile, rootFolderPath = folder, seriesType = "standard",
            seasonFolder = true, monitored = true, addOptions = new { monitor = "all", searchForMissingEpisodes = true }
        }, stop);
        return "dodano, trwa wyszukiwanie odcinków.";
    }

    /// <summary>Requests know the number from TMDB, but Sonarr uses TVDB.</summary>
    async Task<int> TvdbAsync(Show show, CancellationToken stop)
    {
        JsonElement? ids;
        try { ids = await Kinora.TmdbAsync($"tv/{show.TmdbId}/external_ids", stop); }
        catch (Exception e) when (!stop.IsCancellationRequested) { throw new Unavailable($"TMDB nie podało numeru serialu: {e.Message}"); }
        return ids is { } x && x.TryGetProperty("tvdb_id", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() is > 0 and var id ? id
            : throw new Refused("TMDB nie zna numeru TVDB tego serialu. Dodaj go ręcznie w Sonarrze.");
    }

    // --- questions of other plugins, for example „Brakujące odcinki” ---
    /// <summary>Episode 0 stands for the whole season.</summary>
    sealed record Wanted(int Season, int Episode);
    /// <summary>"status": which shows Sonarr has and what it downloads now. "get": look for these episodes of one show. Show is the number from TMDB.</summary>
    sealed record Question(string Action, int Show = 0, string Title = "", Wanted[]? Episodes = null);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public override async Task<string> OnAskedAsync(string question, CancellationToken stop)
    {
        var q = JsonSerializer.Deserialize<Question>(question, Json);
        return q switch
        {
            { Action: "status" } => JsonSerializer.Serialize(await StatusAsync(stop), Json),
            { Action: "get", Show: > 0, Episodes.Length: > 0 } => await GetAsync(new(q.Show, q.Title, null), q.Episodes, stop),
            _ => throw new Exception("Plugin Sonarr nie zna tego pytania.")
        };
    }

    async Task<object> StatusAsync(CancellationToken stop)
    {
        var shows = (await CallAsync(HttpMethod.Get, "series", null, stop)).EnumerateArray().Where(s => Number(s, "tmdbId") > 0).ToDictionary(s => Number(s, "id"), s => Number(s, "tmdbId"));
        var queue = (await CallAsync(HttpMethod.Get, "queue/details?includeEpisode=true", null, stop)).EnumerateArray()
            .Where(q => shows.ContainsKey(Number(q, "seriesId")) && q.TryGetProperty("episode", out var e) && e.ValueKind == JsonValueKind.Object)
            .Select(q =>
            {
                var (episode, status, size, left) = (q.GetProperty("episode"), Text(q, "status"), Amount(q, "size"), Amount(q, "sizeleft"));
                var trouble = status is "failed" or "warning" or "downloadClientUnavailable" || Text(q, "trackedDownloadStatus") is "warning" or "error";
                return new
                {
                    show = shows[Number(q, "seriesId")], season = Number(episode, "seasonNumber"), episode = Number(episode, "episodeNumber"), trouble,
                    text = trouble ? "Problem z pobieraniem, sprawdź w Sonarrze" : status switch
                    {
                        "downloading" => size > 0 ? $"Pobiera się, {Math.Clamp((int)((size - left) * 100 / size), 0, 100)}%" : "Pobiera się", "completed" => "Pobrany, Sonarr przenosi plik", "paused" => "Pobieranie wstrzymane", _ => "W kolejce do pobrania"
                    }
                };
            }).ToList();
        return new { shows = shows.Values, queue };
    }

    static int Number(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
    static double Amount(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    static string Text(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    async Task<string> GetAsync(Show show, Wanted[] wanted, CancellationToken stop)
    {
        var tvdb = await TvdbAsync(show, stop);
        var known = await CallAsync(HttpMethod.Get, $"series?tvdbId={tvdb}", null, stop);
        var isNew = known.ValueKind != JsonValueKind.Array || known.GetArrayLength() == 0;
        int id;
        if (isNew)
        {
            // Only the chosen episodes: nothing else is monitored or searched.
            var (folder, profile) = await TargetAsync(stop);
            id = Number(await CallAsync(HttpMethod.Post, "series", new
            {
                title = show.Title, tvdbId = tvdb, qualityProfileId = profile, rootFolderPath = folder, seriesType = "standard",
                seasonFolder = true, monitored = true, addOptions = new { monitor = "none", searchForMissingEpisodes = false }
            }, stop), "id");
        }
        else id = Number(known[0], "id");

        // Sonarr reads the episodes of a new show in the background and then clears what is monitored. Before that every choice would be lost.
        for (var tries = 0; ; tries++)
        {
            var now = await CallAsync(HttpMethod.Get, $"series/{id}", null, stop);
            if (!now.TryGetProperty("addOptions", out var pending) || pending.ValueKind == JsonValueKind.Null) break;
            if (tries == 30) throw new Unavailable("Sonarr jeszcze wczytuje ten serial. Spróbuj za kilka minut.");
            await Task.Delay(TimeSpan.FromSeconds(2), stop);
        }
        var all = (await CallAsync(HttpMethod.Get, $"episode?seriesId={id}", null, stop)).EnumerateArray()
            .Select(e => (Id: Number(e, "id"), Season: Number(e, "seasonNumber"), Episode: Number(e, "episodeNumber"), HasFile: e.TryGetProperty("hasFile", out var f) && f.ValueKind == JsonValueKind.True)).ToList();
        var chosen = all.Where(e => wanted.Any(w => w.Season == e.Season && (w.Episode == 0 || w.Episode == e.Episode))).ToList();
        if (chosen.Count == 0) throw new Refused("Sonarr nie ma takich odcinków. Może numerować ten serial inaczej niż TMDB.");
        var missing = chosen.Where(e => !e.HasFile).ToList();
        if (missing.Count == 0) throw new Refused("Według Sonarra te pliki są już na dysku. Sprawdź, czy Kinora ma ten sam folder w bibliotece.");

        await CallAsync(HttpMethod.Put, "episode/monitor", new { episodeIds = missing.Select(e => e.Id), monitored = true }, stop);
        if (!isNew) await CallAsync(HttpMethod.Put, "series/editor", new { seriesIds = new[] { id }, monitored = true }, stop);
        var seasons = wanted.Where(w => w.Episode == 0).Select(w => w.Season).Distinct().Where(s => missing.Any(e => e.Season == s)).ToList();
        foreach (var season in seasons) await CallAsync(HttpMethod.Post, "command", new { name = "SeasonSearch", seriesId = id, seasonNumber = season }, stop);
        var single = missing.Where(e => !seasons.Contains(e.Season)).Select(e => e.Id).ToList();
        if (single.Count > 0) await CallAsync(HttpMethod.Post, "command", new { name = "EpisodeSearch", episodeIds = single }, stop);
        await Kinora.LogAsync("Brakujące odcinki", $"{show.Title}: Sonarr szuka odcinków: {missing.Count}.");
        return "ok";
    }

    async Task<List<string>> FoldersAsync(CancellationToken stop) =>
        (await CallAsync(HttpMethod.Get, "rootfolder", null, stop)).EnumerateArray().Select(f => f.GetProperty("path").GetString() ?? "").ToList();
    async Task<List<(int Id, string Name)>> ProfilesAsync(CancellationToken stop) =>
        (await CallAsync(HttpMethod.Get, "qualityprofile", null, stop)).EnumerateArray().Select(p => (Id: p.GetProperty("id").GetInt32(), Name: p.GetProperty("name").GetString() ?? "")).ToList();

    /// <summary>The folder and quality profile from the settings, as Sonarr knows them.</summary>
    async Task<(string Folder, int Profile)> TargetAsync(CancellationToken stop)
    {
        var (folders, profiles) = (await FoldersAsync(stop), await ProfilesAsync(stop));
        if (folders.Count == 0) throw new Refused("Sonarr nie ma folderu na seriale. Dodaj go w Sonarrze: Settings → Media Management → Root Folders.");
        if (profiles.Count == 0) throw new Refused("Sonarr nie ma profilu jakości. Dodaj go w Sonarrze: Settings → Profiles.");
        static string Bare(string path) => path.Trim().TrimEnd('/', '\\');
        var (folder, profile) = (Bare(Kinora.Setting("folder")), Kinora.Setting("profile").Trim());
        var chosen = folder == "" ? folders[0] : folders.Find(f => Bare(f) == folder) ?? throw new Refused($"Sonarr nie ma folderu „{folder}”. Ma: {string.Join(", ", folders)}.");
        var at = profile == "" ? 0 : profiles.FindIndex(p => p.Name.Trim().Equals(profile, StringComparison.OrdinalIgnoreCase));
        return at >= 0 ? (chosen, profiles[at].Id) : throw new Refused($"Sonarr nie ma profilu „{profile}”. Ma: {string.Join(", ", profiles.Select(p => p.Name))}.");
    }

    async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body, CancellationToken stop)
    {
        using var question = new HttpRequestMessage(method, $"{Address}/api/v3/{path}");
        question.Headers.Add("X-Api-Key", Kinora.Setting("key").Trim());
        if (body != null)
        {
            question.Content = JsonContent.Create(body);
            await question.Content.LoadIntoBufferAsync(stop); // with a length: some proxies do not take a body in pieces
        }
        // Two questions must fit in the start of the plugin. Adding takes longer: Sonarr asks its own sources then.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(method == HttpMethod.Get ? 10 : 25));
        try
        {
            using var answer = await Kinora.Http.SendAsync(question, limit.Token);
            var text = await answer.Content.ReadAsStringAsync(limit.Token);
            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Unavailable("Sonarr odrzucił klucz API.", true);
            if (answer.StatusCode == HttpStatusCode.NotFound) throw new Unavailable($"Pod adresem {Address} nie ma Sonarra w wersji 4 lub nowszej.", true);
            if ((int)answer.StatusCode is >= 500 or 408 or 429) throw new Unavailable($"Sonarr zgłosił błąd {(int)answer.StatusCode}.");
            if (!answer.IsSuccessStatusCode) throw new Refused(Reason(text) ?? $"Błąd {(int)answer.StatusCode}.");
            return text == "" ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException) { throw new Unavailable($"Pod adresem {Address} odpowiada coś innego niż Sonarr."); }
        catch (HttpRequestException e) { throw new Unavailable($"Brak połączenia z {Address}: {e.Message}."); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new Unavailable($"{Address} nie odpowiada. Sprawdź adres, port i zaporę na tamtym komputerze."); }
    }

    /// <summary>Sonarr explains a refusal with a list of errors or with one message.</summary>
    static string? Reason(string text)
    {
        try
        {
            var x = JsonSerializer.Deserialize<JsonElement>(text);
            return x.ValueKind == JsonValueKind.Array ? string.Join(" ", x.EnumerateArray().Select(e => e.GetProperty("errorMessage").GetString())) : x.GetProperty("message").GetString();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }
}
