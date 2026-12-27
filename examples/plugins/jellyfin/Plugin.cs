// Plugin Kinory: konta i historia oglądania z serwera Jellyfin.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Net;
using System.Text.Json;

[Plugin("Import użytkowników z Jellyfin", "1.0", Author = "gekomod", Description = "Przenosi konta i historię oglądania. Stare hasła działają dalej: przy pierwszym logowaniu Kinora sprawdza je na starym serwerze. Zostaw plugin włączony, dopóki każdy się nie zaloguje.")]
[Setting("address", "Adres serwera Jellyfin", Help = "Na przykład http://192.168.1.10:8096. Kinora musi się z nim połączyć.")]
[Setting("key", "Klucz API", Kind = SettingKind.Secret, Help = "Jellyfin → Panel → Klucze API → dodaj nowy.")]
[Setting("repeat", "Powtarzaj codziennie", Kind = SettingKind.Switch, Default = "false", Help = "Gdy ktoś jeszcze ogląda na starym serwerze. Nowsze wpisy w Kinorze zostają.")]
public class JellyfinImportPlugin : KinoraPlugin
{
    const int Page = 500;
    sealed record Done(string Address, DateTime Last, bool Repeat);
    sealed record Account(string Id, string Name, bool Disabled, bool HasPassword, bool Rated, HashSet<string>? Folders);

    string _address = "";
    DateTime _retry;
    string StateFile => Path.Combine(Kinora.DataFolder, "import.json");
    bool Repeat => Kinora.IsOn("repeat");

    public override TimeSpan? Every => TimeSpan.FromSeconds(10);

    public override async Task StartAsync(CancellationToken stop)
    {
        _address = Kinora.Setting("address").Trim().TrimEnd('/');
        if (!Uri.TryCreate(_address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new Exception("Wpisz w ustawieniach adres serwera Jellyfin, na przykład http://192.168.1.10:8096.");
        if (Kinora.Setting("key").Trim() is not { Length: > 0 } key || !key.All(char.IsAsciiLetterOrDigit)) throw new Exception("Wpisz w ustawieniach klucz API z panelu Jellyfin.");
        // Later the old server may be off for a moment, and this plugin is still needed for the passwords.
        if (Load() == null) await AccountsAsync(stop);
    }

    public override async Task OnTimerAsync(CancellationToken stop)
    {
        var done = Load();
        if (DateTime.UtcNow < _retry || done != null && !(Repeat && (!done.Repeat || DateTime.UtcNow - done.Last > TimeSpan.FromDays(1)))) return;
        _retry = DateTime.UtcNow.AddMinutes(30); // after a failure
        await ImportAsync(done == null, stop);
        await File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(new Done(_address, DateTime.UtcNow, Repeat)), stop);
    }

    public override async Task<bool> CheckPasswordAsync(string login, string password, CancellationToken stop)
    {
        using var ask = Request(HttpMethod.Post, "Users/AuthenticateByName", null);
        ask.Content = JsonContent.Create(new { Username = login, Pw = password }, options: new JsonSerializerOptions()); // exactly these capital letters
        using var answer = await SendAsync(ask, stop);
        // Jellyfin says 401 to a wrong password and 403 to a blocked account.
        if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return false;
        var body = await ReadAsync(answer, stop);
        var right = body.TryGetProperty("User", out var user) && string.Equals(Text(user, "Name"), login, StringComparison.OrdinalIgnoreCase);
        if (Text(body, "AccessToken") is { } token)
            try { using var bye = Request(HttpMethod.Post, "Sessions/Logout", token); (await SendAsync(bye, stop)).Dispose(); }
            catch (Exception) { /* the password is checked, only an entry on the list of devices stays there */ }
        return right;
    }

    async Task ImportAsync(bool first, CancellationToken stop)
    {
        var library = new Library(await Kinora.GetMediaAsync());
        if (library.Empty) throw new Exception("Biblioteka Kinory jest pusta. Najpierw przeskanuj filmy, import ruszy sam.");
        var accounts = await AccountsAsync(stop);
        var shows = new Dictionary<string, (string? Tmdb, string? Imdb)>();
        await foreach (var show in ItemsAsync("includeItemTypes=Series", stop)) shows[Text(show, "Id") ?? ""] = Ids(show);
        var (lines, missing, changed) = (new List<string>(), new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase), false);
        foreach (var account in accounts)
        {
            if (account.Disabled) { lines.Add($"• {account.Name}: pominięto, konto jest zablokowane na starym serwerze"); continue; }
            bool added;
            try { added = await Kinora.AddUserAsync(account.Name, account.Name, account.Folders); }
            catch (Exception e) when (!stop.IsCancellationRequested) { lines.Add($"• {account.Name}: pominięto. {e.Message}"); continue; }

            var found = new Dictionary<long, WatchedItem>();
            var (seen, lost) = (new HashSet<string>(), 0);
            foreach (var filter in new[] { "isPlayed=true", "filters=IsResumable" })
                await foreach (var item in ItemsAsync($"userId={account.Id}&includeItemTypes=Movie,Episode&{filter}", stop))
                {
                    if (!seen.Add(Text(item, "Id") ?? "") || !item.TryGetProperty("UserData", out var data)) continue;
                    var watched = new WatchedItem(0, data.TryGetProperty("Played", out var p) && p.ValueKind == JsonValueKind.True, TimeSpan.FromTicks(Number(data, "PlaybackPositionTicks") ?? 0),
                        data.TryGetProperty("LastPlayedDate", out var d) && d.ValueKind == JsonValueKind.String && d.TryGetDateTimeOffset(out var when) ? when.UtcDateTime : null);
                    var mine = library.Find(item, shows);
                    if (mine.Count == 0) { lost++; missing.Add(Title(item)); }
                    foreach (var id in mine)
                        if (!found.TryGetValue(id, out var other) || (watched.When ?? DateTime.MinValue) > (other.When ?? DateTime.MinValue)) found[id] = watched with { MediaId = id };
                }
            var count = await Kinora.AddWatchedAsync(account.Name, found.Values, "Jellyfin");
            changed |= added || count > 0;
            lines.Add($"• {account.Name}: {(added ? "nowe konto" : "konto już było")}, dopisane tytuły: {count}, brak w Kinorze: {lost}"
                + (added && !account.HasPassword ? ". Na starym serwerze nie ma hasła, ustaw je na stronie Użytkownicy" : "")
                + (added && account.Folders != null ? $". Widzi tylko biblioteki o tych samych nazwach: {(account.Folders.Count == 0 ? "żadnej" : string.Join(", ", account.Folders))}" : "")
                + (added && account.Rated ? ". Uwaga: miało limit wieku, którego Kinora nie ma" : ""));
        }
        if (!first && !changed) return;
        if (missing.Count > 0) lines.Add($"\nNie znaleziono w Kinorze ({missing.Count}): " + string.Join("; ", missing.Take(40)) + (missing.Count > 40 ? "…" : ""));
        await Kinora.LogAsync("Import z Jellyfin zakończony", "\n" + string.Join("\n", lines));
    }

    /// <summary>What is in Kinora, by the numbers of TMDB and IMDb, then by the name of the file.</summary>
    sealed class Library(IReadOnlyList<MediaItem> media)
    {
        readonly ILookup<string, long> _byNumber = media.SelectMany(m => new[] { m.TmdbId is { } t ? "tmdb" + t : null, m.ImdbId is { Length: > 0 } i ? "imdb" + i : null }.Where(n => n != null)
            .Select(n => (Key: m.Type == "movie" ? n! : $"{n}|{m.Season}|{m.Episode}", m.Id))).ToLookup(x => x.Key, x => x.Id);
        readonly ILookup<string, long> _byFile = media.ToLookup(m => File(m.Path), m => m.Id, StringComparer.OrdinalIgnoreCase);
        public bool Empty => media.Count == 0;

        public List<long> Find(JsonElement item, Dictionary<string, (string? Tmdb, string? Imdb)> shows)
        {
            var parts = new List<string> { "" };
            var numbers = Ids(item);
            if (Text(item, "Type") == "Episode")
            {
                numbers = shows.GetValueOrDefault(Text(item, "SeriesId") ?? "");
                var (season, from) = (Number(item, "ParentIndexNumber"), Number(item, "IndexNumber"));
                var to = Number(item, "IndexNumberEnd") is { } end && end > from && end - from <= 10 ? end : from;
                parts = season == null || from == null ? [] : Enumerable.Range((int)from.Value, (int)(to!.Value - from.Value) + 1).Select(n => $"|{season}|{n}").ToList();
            }
            foreach (var number in new[] { numbers.Tmdb is { } t ? "tmdb" + t : null, numbers.Imdb is { } i ? "imdb" + i : null })
                if (number != null && parts.SelectMany(p => _byNumber[number + p]).Distinct().ToList() is { Count: > 0 } found) return found;
            // The same name in many folders, for example "01.mkv", says nothing.
            return Text(item, "Path") is { } path && _byFile[File(path)].ToList() is { Count: 1 } same ? same : [];
        }

        static string File(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
    }

    async Task<List<Account>> AccountsAsync(CancellationToken stop)
    {
        var users = await GetAsync("Users", stop);
        if (users.ValueKind != JsonValueKind.Array) throw new Exception("Pod tym adresem nie odpowiada Jellyfin.");
        Dictionary<string, string>? names = null;
        var list = new List<Account>();
        foreach (var user in users.EnumerateArray())
        {
            if (Text(user, "Id") is not { } id || Text(user, "Name") is not { } name) continue;
            user.TryGetProperty("Policy", out var policy);
            HashSet<string>? folders = null;
            if (policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("EnableAllFolders", out var all) && all.ValueKind == JsonValueKind.False)
            {
                names ??= (await GetAsync("Library/MediaFolders", stop)).GetProperty("Items").EnumerateArray().ToDictionary(f => Plain(Text(f, "Id")), f => Text(f, "Name") ?? "");
                folders = policy.TryGetProperty("EnabledFolders", out var some) && some.ValueKind == JsonValueKind.Array ? some.EnumerateArray().Select(f => names.GetValueOrDefault(Plain(f.GetString()), "")).Where(n => n != "").ToHashSet() : [];
            }
            list.Add(new(id, name, Is(policy, "IsDisabled"), !user.TryGetProperty("HasPassword", out var has) || has.ValueKind != JsonValueKind.False, Number(policy, "MaxParentalRating") != null, folders));
        }
        return list;
    }

    async IAsyncEnumerable<JsonElement> ItemsAsync(string query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken stop)
    {
        for (var start = 0; ; start += Page)
        {
            var items = (await GetAsync($"Items?recursive=true&fields=ProviderIds,Path&enableImages=false&collapseBoxSetItems=false&sortBy=SortName,DateCreated&startIndex={start}&limit={Page}&{query}", stop)).GetProperty("Items");
            foreach (var item in items.EnumerateArray()) yield return item;
            if (items.GetArrayLength() < Page) yield break;
        }
    }

    async Task<JsonElement> GetAsync(string path, CancellationToken stop)
    {
        using var ask = Request(HttpMethod.Get, path, Kinora.Setting("key").Trim());
        using var answer = await SendAsync(ask, stop);
        if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Exception("Jellyfin odrzucił klucz API. Skopiuj go jeszcze raz z panelu Jellyfin.");
        return await ReadAsync(answer, stop);
    }

    HttpRequestMessage Request(HttpMethod method, string path, string? token)
    {
        var ask = new HttpRequestMessage(method, $"{_address}/{path}");
        ask.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Client=\"Kinora\", Device=\"Kinora Server\", DeviceId=\"kinora-import\", Version=\"{Kinora.ServerVersion}\"" + (token == null ? "" : $", Token=\"{token}\""));
        return ask;
    }

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage ask, CancellationToken stop)
    {
        try { return await Kinora.Http.SendAsync(ask, stop); }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !stop.IsCancellationRequested) { throw new Exception("Brak połączenia z serwerem Jellyfin. Sprawdź adres i czy serwer działa."); }
    }

    static async Task<JsonElement> ReadAsync(HttpResponseMessage answer, CancellationToken stop)
    {
        if (!answer.IsSuccessStatusCode) throw new Exception($"Jellyfin odpowiedział błędem {(int)answer.StatusCode}. Sprawdź adres.");
        try { return await answer.Content.ReadFromJsonAsync<JsonElement>(stop); }
        catch (JsonException) { throw new Exception("Pod tym adresem nie odpowiada Jellyfin."); }
    }

    Done? Load()
    {
        try { return JsonSerializer.Deserialize<Done>(File.ReadAllText(StateFile)) is { } done && done.Address == _address ? done : null; }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    static (string? Tmdb, string? Imdb) Ids(JsonElement item)
    {
        if (!item.TryGetProperty("ProviderIds", out var ids) || ids.ValueKind != JsonValueKind.Object) return default;
        string? Get(string name) => ids.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } p && p.Value.GetString() is { Length: > 0 } v ? v : null;
        return (Get("Tmdb"), Get("Imdb"));
    }
    static string Title(JsonElement item) => Text(item, "Type") == "Episode" ? $"{Text(item, "SeriesName")} S{Number(item, "ParentIndexNumber"):00}E{Number(item, "IndexNumber"):00}" : $"{Text(item, "Name")}{(Number(item, "ProductionYear") is { } y ? $" ({y})" : "")}";
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static long? Number(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
    static bool Is(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static string Plain(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
}
