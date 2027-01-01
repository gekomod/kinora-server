// Plugin Kinory: film z prośby, przy której administrator kliknął „Dodam”, trafia do Radarra, a ten go szuka i pobiera.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Text.Json;

[Plugin("Radarr", "1.2", Author = "gekomod", Description = "Po kliknięciu „Dodam” przy prośbie wysyła film do Radarra, który go szuka i pobiera. Seriali Radarr nie obsługuje.")]
[Setting("url", "Adres Radarra", Help = "Na przykład http://192.168.1.10:7878. Gdy Kinora działa w Dockerze, „localhost” oznacza jej kontener, więc wpisz adres komputera.")]
[Setting("key", "Klucz API", Kind = SettingKind.Secret, Help = "Radarr: Settings → General → API Key.")]
[Setting("folder", "Folder na filmy", Kind = SettingKind.Choice, Help = "Lista z Radarra: Settings → Media Management → Root Folders. Kinora musi mieć ten sam folder w bibliotece.")]
[Setting("profile", "Profil jakości", Kind = SettingKind.Choice, Help = "W jakiej jakości pobierać. Lista z Radarra: Settings → Profiles.")]
public class RadarrPlugin : KinoraPlugin
{
    sealed record Film(int TmdbId, string Title, int? Year) { public string Name => Year is { } year ? $"{Title} ({year})" : Title; }
    /// <summary>The film waits: Radarr does not answer, or the address or key must be corrected (Settings).</summary>
    sealed class Unavailable(string message, bool settings = false) : Exception(message) { public bool Settings => settings; }
    /// <summary>Radarr answered that it will not do it.</summary>
    sealed class Refused(string message) : Exception(message);

    List<Film> _waiting = [];
    string WaitingFile => Path.Combine(Kinora.DataFolder, "waiting.json");
    string KnownFile => Path.Combine(Kinora.DataFolder, "address.txt");
    string Address => Kinora.Setting("url").Trim().TrimEnd('/');

    /// <summary>Only for films that could not be sent. Without them it asks nobody.</summary>
    public override TimeSpan? Every => TimeSpan.FromMinutes(5);

    void CheckAddress()
    {
        if (Address == "" || Kinora.Setting("key").Trim() == "") throw new Exception("Wpisz adres Radarra i klucz API.");
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new Exception("Adres Radarra ma postać http://192.168.1.10:7878.");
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
        try { if (File.Exists(WaitingFile)) _waiting = JsonSerializer.Deserialize<List<Film>>(await File.ReadAllTextAsync(WaitingFile, stop)) ?? []; }
        catch (JsonException) { /* cut off by a power failure */ }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(25)); // the server waits 30
        try
        {
            await TargetAsync(stop);
            await File.WriteAllTextAsync(KnownFile, Address, stop);
        }
        // Radarr that worked before may just be starting together with Kinora. A new address that does not answer is a mistake.
        catch (Unavailable e) when (!e.Settings && File.Exists(KnownFile) && File.ReadAllText(KnownFile) == Address)
        {
            await Kinora.LogAsync("Radarr nie odpowiada", $"{e.Message} Filmy z próśb poczekają.", true);
            return;
        }
        catch (Exception e) when (e is Unavailable or Refused) { throw new Exception(e.Message); } // the panel shows the name of the class
        try { await SendWaitingAsync(limit.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { /* the timer sends the rest */ }
    }

    public override async Task OnTitleDecidedAsync(TitleRequest request, bool accepted, CancellationToken stop)
    {
        if (request.Type != "movie") return;
        _waiting.RemoveAll(f => f.TmdbId == request.TmdbId);
        if (accepted) _waiting.Add(new(request.TmdbId, request.Title, request.Year));
        await SaveAsync(stop);
        if (accepted && await SendWaitingAsync(stop) is { } problem) await Kinora.LogAsync("Film czeka na Radarra", $"{request.Title}: {problem} Plugin będzie ponawiał próbę co 5 minut.", true);
    }

    public override Task OnTimerAsync(CancellationToken stop) => _waiting.Count == 0 ? Task.CompletedTask : SendWaitingAsync(stop);

    Task SaveAsync(CancellationToken stop) => File.WriteAllTextAsync(WaitingFile, JsonSerializer.Serialize(_waiting), stop);

    /// <summary>Null when nothing waits any more, otherwise why it still does.</summary>
    async Task<string?> SendWaitingAsync(CancellationToken stop)
    {
        foreach (var film in _waiting.ToList())
        {
            try { await Kinora.LogAsync("Film z prośby", $"{film.Name}: {await SendAsync(film, stop)}"); }
            catch (Unavailable e) { return e.Message; }
            catch (Refused e) { await Kinora.LogAsync("Radarr nie przyjął filmu", $"{film.Name}: {e.Message} Aby spróbować ponownie, przy prośbie kliknij „Odrzuć”, „Przywróć” i „Dodam”.", true); }
            _waiting.Remove(film);
            await SaveAsync(stop);
        }
        return null;
    }

    async Task<string> SendAsync(Film film, CancellationToken stop)
    {
        var known = await CallAsync(HttpMethod.Get, $"movie?tmdbId={film.TmdbId}", null, stop);
        if (known.ValueKind == JsonValueKind.Array && known.GetArrayLength() > 0)
        {
            var (movie, id) = (known[0], known[0].GetProperty("id").GetInt32());
            if (movie.TryGetProperty("hasFile", out var has) && has.ValueKind == JsonValueKind.True) return "Radarr ma już ten plik.";
            await CallAsync(HttpMethod.Put, "movie/editor", new { movieIds = new[] { id }, monitored = true }, stop);
            await CallAsync(HttpMethod.Post, "command", new { name = "MoviesSearch", movieIds = new[] { id } }, stop);
            return "był już w Radarrze, trwa ponowne wyszukiwanie.";
        }
        var (folder, profile) = await TargetAsync(stop);
        await CallAsync(HttpMethod.Post, "movie", new
        {
            title = film.Title, year = film.Year ?? 0, tmdbId = film.TmdbId, qualityProfileId = profile, rootFolderPath = folder,
            monitored = true, minimumAvailability = "released", addOptions = new { searchForMovie = true }
        }, stop);
        return "dodano, trwa wyszukiwanie.";
    }

    async Task<List<string>> FoldersAsync(CancellationToken stop) =>
        (await CallAsync(HttpMethod.Get, "rootfolder", null, stop)).EnumerateArray().Select(f => f.GetProperty("path").GetString() ?? "").ToList();
    async Task<List<(int Id, string Name)>> ProfilesAsync(CancellationToken stop) =>
        (await CallAsync(HttpMethod.Get, "qualityprofile", null, stop)).EnumerateArray().Select(p => (Id: p.GetProperty("id").GetInt32(), Name: p.GetProperty("name").GetString() ?? "")).ToList();

    /// <summary>The folder and quality profile from the settings, as Radarr knows them.</summary>
    async Task<(string Folder, int Profile)> TargetAsync(CancellationToken stop)
    {
        var (folders, profiles) = (await FoldersAsync(stop), await ProfilesAsync(stop));
        if (folders.Count == 0) throw new Refused("Radarr nie ma folderu na filmy. Dodaj go w Radarrze: Settings → Media Management → Root Folders.");
        if (profiles.Count == 0) throw new Refused("Radarr nie ma profilu jakości. Dodaj go w Radarrze: Settings → Profiles.");
        static string Bare(string path) => path.Trim().TrimEnd('/', '\\');
        var (folder, profile) = (Bare(Kinora.Setting("folder")), Kinora.Setting("profile").Trim());
        var chosen = folder == "" ? folders[0] : folders.Find(f => Bare(f) == folder) ?? throw new Refused($"Radarr nie ma folderu „{folder}”. Ma: {string.Join(", ", folders)}.");
        var at = profile == "" ? 0 : profiles.FindIndex(p => p.Name.Trim().Equals(profile, StringComparison.OrdinalIgnoreCase));
        return at >= 0 ? (chosen, profiles[at].Id) : throw new Refused($"Radarr nie ma profilu „{profile}”. Ma: {string.Join(", ", profiles.Select(p => p.Name))}.");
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
        // Two questions must fit in the start of the plugin. Adding takes longer: Radarr asks its own sources then.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(method == HttpMethod.Get ? 10 : 25));
        try
        {
            using var answer = await Kinora.Http.SendAsync(question, limit.Token);
            var text = await answer.Content.ReadAsStringAsync(limit.Token);
            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Unavailable("Radarr odrzucił klucz API.", true);
            if (answer.StatusCode == HttpStatusCode.NotFound) throw new Unavailable($"Pod adresem {Address} nie ma Radarra w wersji 3 lub nowszej.", true);
            if ((int)answer.StatusCode is >= 500 or 408 or 429) throw new Unavailable($"Radarr zgłosił błąd {(int)answer.StatusCode}.");
            if (!answer.IsSuccessStatusCode) throw new Refused(Reason(text) ?? $"Błąd {(int)answer.StatusCode}.");
            return text == "" ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException) { throw new Unavailable($"Pod adresem {Address} odpowiada coś innego niż Radarr."); }
        catch (HttpRequestException e) { throw new Unavailable($"Brak połączenia z {Address}: {e.Message}."); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new Unavailable($"{Address} nie odpowiada. Sprawdź adres, port i zaporę na tamtym komputerze."); }
    }

    /// <summary>Radarr explains a refusal with a list of errors or with one message.</summary>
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
