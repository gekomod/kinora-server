// Plugin Kinory: serial z prośby, przy której administrator kliknął „Dodam”, trafia do Sonarra, a ten szuka odcinków i je pobiera.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Text.Json;

[Plugin("Sonarr", "1.0", Author = "gekomod", Description = "Po kliknięciu „Dodam” przy prośbie wysyła serial do Sonarra, który szuka wszystkich odcinków i je pobiera. Filmy obsługuje plugin „Radarr”.")]
[Setting("url", "Adres Sonarra", Help = "Na przykład http://192.168.1.10:8989. Gdy Kinora działa w Dockerze, „localhost” oznacza jej kontener, więc wpisz adres komputera.")]
[Setting("key", "Klucz API", Kind = SettingKind.Secret, Help = "Sonarr: Settings → General → API Key.")]
[Setting("folder", "Folder na seriale", Help = "Tak jak w Sonarrze: Settings → Media Management → Root Folders. Puste: pierwszy z listy. Kinora musi mieć ten sam folder w bibliotece.")]
[Setting("profile", "Profil jakości", Help = "Nazwa z Sonarra: Settings → Profiles. Puste: pierwszy z listy.")]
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

    public override async Task StartAsync(CancellationToken stop)
    {
        if (Address == "" || Kinora.Setting("key").Trim() == "") throw new Exception("Wpisz adres Sonarra i klucz API.");
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new Exception("Adres Sonarra ma postać http://192.168.1.10:8989.");
        try { if (File.Exists(WaitingFile)) _waiting = JsonSerializer.Deserialize<List<Show>>(await File.ReadAllTextAsync(WaitingFile, stop)) ?? []; }
        catch (JsonException) { /* cut off by a power failure */ }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(20)); // the server waits 30
        try
        {
            await TargetAsync(limit.Token);
            await File.WriteAllTextAsync(KnownFile, Address, stop);
        }
        // Sonarr that worked before may just be starting together with Kinora. A new address that does not answer is a mistake.
        catch (Unavailable e) when (!e.Settings && File.Exists(KnownFile) && File.ReadAllText(KnownFile) == Address)
        {
            await Kinora.LogAsync("Sonarr nie odpowiada", $"{e.Message} Seriale z próśb poczekają.", true);
            return;
        }
        catch (Exception e) when (e is Unavailable or Refused) { throw new Exception(e.Message); } // the panel shows the name of the class
        await SendWaitingAsync(limit.Token);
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

    /// <summary>The folder and quality profile from the settings, as Sonarr knows them.</summary>
    async Task<(string Folder, int Profile)> TargetAsync(CancellationToken stop)
    {
        var folders = (await CallAsync(HttpMethod.Get, "rootfolder", null, stop)).EnumerateArray().Select(f => f.GetProperty("path").GetString() ?? "").ToList();
        var profiles = (await CallAsync(HttpMethod.Get, "qualityprofile", null, stop)).EnumerateArray().Select(p => (Id: p.GetProperty("id").GetInt32(), Name: p.GetProperty("name").GetString() ?? "")).ToList();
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
        try
        {
            using var answer = await Kinora.Http.SendAsync(question, stop);
            var text = await answer.Content.ReadAsStringAsync(stop);
            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Unavailable("Sonarr odrzucił klucz API.", true);
            if (answer.StatusCode == HttpStatusCode.NotFound) throw new Unavailable($"Pod adresem {Address} nie ma Sonarra w wersji 4 lub nowszej.", true);
            if ((int)answer.StatusCode is >= 500 or 408 or 429) throw new Unavailable($"Sonarr zgłosił błąd {(int)answer.StatusCode}.");
            if (!answer.IsSuccessStatusCode) throw new Refused(Reason(text) ?? $"Błąd {(int)answer.StatusCode}.");
            return text == "" ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException) { throw new Unavailable($"Pod adresem {Address} odpowiada coś innego niż Sonarr."); }
        catch (HttpRequestException e) { throw new Unavailable($"Brak połączenia z {Address}: {e.Message}."); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new Unavailable("Sonarr nie odpowiedział na czas."); }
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
