using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KINORA.Server;

sealed class SubtitleException(string message, bool quota = false) : Exception(message) { public bool Quota => quota; }
sealed record FoundSubtitle(long FileId, string Name, int Downloads, bool HashMatch, bool HearingImpaired, bool Machine);

/// <summary>Finds subtitles on OpenSubtitles.com and saves them next to the film, or in the data folder when the film's folder is read-only.</summary>
sealed class OpenSubtitles(Database db, IHttpClientFactory http)
{
    static readonly string Address = (Environment.GetEnvironmentVariable("KINORA_OPENSUBTITLES_URL") ?? "https://api.opensubtitles.com").TrimEnd('/');
    readonly SemaphoreSlim _login = new(1, 1);
    readonly SemaphoreSlim _pace = new(1, 1);
    string _base = Address;
    string? _token, _tokenFor, _refused;
    DateTime _tokenUntil;
    public int? Remaining { get; private set; }

    public async Task<bool> IsConfiguredAsync() => !string.IsNullOrWhiteSpace(await db.GetSettingAsync("opensubtitles_key"));
    public void Forget() { _token = _refused = null; _base = Address; Remaining = null; }

    static bool Trusted(Uri uri) => uri.Scheme == "https" && (uri.Host == "opensubtitles.com" || uri.Host.EndsWith(".opensubtitles.com", StringComparison.Ordinal)) || uri.GetLeftPart(UriPartial.Authority) == Address;

    async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, bool signed, CancellationToken stop)
    {
        var key = await db.GetSettingAsync("opensubtitles_key");
        if (string.IsNullOrWhiteSpace(key)) throw new SubtitleException("Najpierw wpisz klucz OpenSubtitles w zakładce Ogólne.");
        var token = signed ? await TokenAsync(stop) : null;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, (signed ? _base : Address) + "/api/v1" + path);
            request.Headers.Add("Api-Key", key.Trim());
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (token != null) request.Headers.Authorization = new("Bearer", token);
            if (body != null) request.Content = JsonContent.Create(body);
            HttpResponseMessage response;
            try
            {
                await _pace.WaitAsync(stop); // at most a few requests per second are allowed
                try { response = await http.CreateClient("opensubtitles").SendAsync(request, stop); await Task.Delay(300, stop); }
                finally { _pace.Release(); }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !stop.IsCancellationRequested) { throw new SubtitleException("Nie można połączyć się z OpenSubtitles."); }
            using (response)
            {
                if (response.IsSuccessStatusCode)
                    try { return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(stop), cancellationToken: stop); }
                    catch (JsonException) { throw new SubtitleException("OpenSubtitles odpowiedziało w nieznany sposób."); }
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2) { await Task.Delay(1500, stop); continue; }
                if (response.StatusCode == HttpStatusCode.Unauthorized && token != null && attempt == 0) { _token = null; token = await TokenAsync(stop); continue; }
                throw response.StatusCode switch
                {
                    HttpStatusCode.NotAcceptable => new SubtitleException("Wykorzystano dzienny limit pobrań OpenSubtitles.", true),
                    HttpStatusCode.TooManyRequests => new SubtitleException("OpenSubtitles prosi o przerwę. Spróbuj za minutę.", true),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new SubtitleException(path == "/login" ? "Błędny login lub hasło OpenSubtitles." : "OpenSubtitles odrzuciło klucz API.", true),
                    var code => new SubtitleException($"OpenSubtitles odpowiedziało błędem {(int)code}.")
                };
            }
        }
    }

    /// <summary>Null without an account: a few downloads a day work with the key alone.</summary>
    async Task<string?> TokenAsync(CancellationToken stop)
    {
        var user = await db.GetSettingAsync("opensubtitles_user");
        var password = await db.GetSettingAsync("opensubtitles_password");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)) return null;
        await _login.WaitAsync(stop);
        try
        {
            if (_token != null && _tokenFor == user && DateTime.UtcNow < _tokenUntil) return _token;
            // Repeating a refused password can block the account.
            var pair = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "\n" + password)));
            if (_refused == pair) throw new SubtitleException("Błędny login lub hasło OpenSubtitles. Popraw je w zakładce Ogólne.", true);
            try
            {
                using var answer = await SendAsync(HttpMethod.Post, "/login", new { username = user, password }, false, stop);
                _token = answer.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
                if (answer.RootElement.TryGetProperty("base_url", out var b) && b.GetString() is { Length: > 0 } host && Uri.TryCreate(host.Contains("://") ? host : "https://" + host, UriKind.Absolute, out var uri) && Trusted(uri)) _base = uri.GetLeftPart(UriPartial.Authority);
            }
            catch (SubtitleException e) when (e.Message.StartsWith("Błędny login", StringComparison.Ordinal)) { _refused = pair; throw; }
            _tokenFor = user;
            _tokenUntil = DateTime.UtcNow.AddHours(12);
            return _token;
        }
        finally { _login.Release(); }
    }

    public async Task TestAsync(CancellationToken stop)
    {
        using var answer = await SendAsync(HttpMethod.Get, "/subtitles?imdb_id=1375666&languages=en", null, false, stop);
        await TokenAsync(stop);
    }

    public async Task<List<FoundSubtitle>> SearchAsync(Entry e, string language, CancellationToken stop)
    {
        var q = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["languages"] = language };
        // The size and both ends of the file name exactly this release, so the subtitles fit in time.
        if (Hash(e.Row.Path) is { } hash) q["moviehash"] = hash;
        if (e.Type == "Episode")
        {
            if (e.Row.TmdbId is { } show) q["parent_tmdb_id"] = show.ToString(); else q["query"] = e.Series!.Name.ToLowerInvariant();
            q["season_number"] = (e.SeasonNumber ?? 1).ToString();
            if (e.Number is { } n) q["episode_number"] = n.ToString();
        }
        else if (e.Row.ImdbId is { } imdb) q["imdb_id"] = imdb[2..].TrimStart('0');
        else if (e.Row.TmdbId is { } film) q["tmdb_id"] = film.ToString();
        else { q["query"] = e.Name.ToLowerInvariant(); if (e.Row.Year is { } year) q["year"] = year.ToString(); }
        using var answer = await SendAsync(HttpMethod.Get, "/subtitles?" + string.Join('&', q.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value))), null, false, stop);
        var found = new List<FoundSubtitle>();
        if (answer.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var x in data.EnumerateArray())
            {
                if (!x.TryGetProperty("attributes", out var a) || !a.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1) continue; // two files are for a film cut in two
                bool Is(string name) => a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
                string Text(JsonElement from, string name) => from.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                if (!files[0].TryGetProperty("file_id", out var id) || !id.TryGetInt64(out var number) || Is("foreign_parts_only")) continue;
                var title = Text(a, "release") is { Length: > 0 } release ? release : Text(files[0], "file_name");
                found.Add(new(number, title.Length > 0 ? title : "Napisy", a.TryGetProperty("download_count", out var d) && d.TryGetInt32(out var count) ? count : 0, Is("moviehash_match"), Is("hearing_impaired"), Is("ai_translated") || Is("machine_translated")));
            }
        var mine = Words(Path.GetFileNameWithoutExtension(e.Row.Path));
        return [.. found.DistinctBy(f => f.FileId).OrderByDescending(f => f.HashMatch).ThenBy(f => f.Machine).ThenByDescending(f => Words(f.Name).Count(mine.Contains)).ThenBy(f => f.HearingImpaired).ThenByDescending(f => f.Downloads)];
    }

    static HashSet<string> Words(string s) => [.. Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 1)];

    public async Task<string> DownloadAsync(Entry e, long fileId, string language, CancellationToken stop)
    {
        using var answer = await SendAsync(HttpMethod.Post, "/download", new { file_id = fileId, sub_format = "srt" }, true, stop);
        if (answer.RootElement.TryGetProperty("remaining", out var left) && left.TryGetDouble(out var remaining)) Remaining = (int)remaining;
        if (!answer.RootElement.TryGetProperty("link", out var link) || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var uri) || !Trusted(uri)) throw new SubtitleException("OpenSubtitles nie podało adresu napisów.");
        byte[] data;
        try { data = await http.CreateClient("opensubtitles").GetByteArrayAsync(uri, stop); }
        catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException && !stop.IsCancellationRequested) { throw new SubtitleException("Nie udało się pobrać pliku z napisami."); }
        var text = PlaybackFiles.Decode(data);
        if (!text.Contains("-->")) throw new SubtitleException("Pobrany plik nie zawiera napisów.");
        try { return await SaveAsync(Path.GetDirectoryName(e.Row.Path)!, e.Row.Path, language, text, stop); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return await SaveAsync(PlaybackFiles.DownloadedFolder(e.Row.Path)!, e.Row.Path, language, text, stop); }
    }

    static async Task<string> SaveAsync(string folder, string video, string language, string text, CancellationToken stop)
    {
        Directory.CreateDirectory(folder);
        for (var i = 1; ; i++)
        {
            var file = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(video)}.{language}{(i > 1 ? "." + i : "")}.srt");
            if (File.Exists(file)) continue;
            var part = file + ".part";
            await File.WriteAllTextAsync(part, text, new UTF8Encoding(false), stop);
            File.Move(part, file);
            return file;
        }
    }

    /// <summary>The checksum used by OpenSubtitles: the size plus the first and the last 64 KiB.</summary>
    public static string? Hash(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            const int part = 65536;
            if (f.Length < part * 2) return null;
            var sum = (ulong)f.Length;
            var buffer = new byte[part];
            foreach (var at in new[] { 0, f.Length - part })
            {
                f.Position = at;
                f.ReadExactly(buffer);
                for (var i = 0; i < part; i += 8) sum = unchecked(sum + BitConverter.ToUInt64(buffer, i));
            }
            return sum.ToString("x16");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

sealed record SubtitleSettings(string? ApiKey, string? Username, string? Password);
sealed record SubtitleChoice(long FileId, string? Language);

static class SubtitleAdmin
{
    static readonly string[] Languages = ["pl", "en", "de"];

    public static void MapSubtitleAdmin(this WebApplication app, Database db, EventLogStore events)
    {
        app.MapGet("/api/v1/admin/subtitles/settings", async (OpenSubtitles online) => Results.Ok(new { configured = await online.IsConfiguredAsync(), username = await db.GetSettingAsync("opensubtitles_user") ?? "", remaining = online.Remaining }));
        app.MapPost("/api/v1/admin/subtitles/settings", async (SubtitleSettings r, OpenSubtitles online, CancellationToken stop) =>
        {
            if (!string.IsNullOrWhiteSpace(r.ApiKey)) await db.SetSettingAsync("opensubtitles_key", r.ApiKey.Trim());
            if (r.Username != null) await db.SetSettingAsync("opensubtitles_user", r.Username.Trim());
            if (!string.IsNullOrEmpty(r.Password) || r.Username?.Trim() == "") await db.SetSettingAsync("opensubtitles_password", r.Password ?? "");
            online.Forget();
            try { await online.TestAsync(stop); return Results.Ok(new { status = "ok" }); }
            catch (SubtitleException e) { return Results.BadRequest(new { error = "Zapisano, ale: " + e.Message }); }
        });

        async Task<Entry?> Find(long id, JellyfinCatalog catalog) { var all = await catalog.GetAsync(); return all.Movies.Concat(all.Series.SelectMany(s => s.Episodes)).FirstOrDefault(e => e.Row.Id == id); }
        app.MapGet("/api/v1/admin/media/{id:long}/subtitles", async (long id, string? language, OpenSubtitles online, JellyfinCatalog catalog, CancellationToken stop) =>
        {
            if (await Find(id, catalog) is not { } e) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            var files = PlaybackFiles.FindSubtitles(e.Row.Path).Select(f => f.Label + " · " + Path.GetFileName(f.Path));
            if (language == null) return Results.Ok(new { files, configured = await online.IsConfiguredAsync(), results = Array.Empty<FoundSubtitle>() });
            if (!Languages.Contains(language)) return Results.BadRequest(new { error = "Nieznany język napisów." });
            try { return Results.Ok(new { files, configured = true, results = (await online.SearchAsync(e, language, stop)).Take(30) }); }
            catch (SubtitleException x) { return Results.BadRequest(new { error = x.Message }); }
        });
        app.MapPost("/api/v1/admin/media/{id:long}/subtitles", async (long id, SubtitleChoice r, OpenSubtitles online, JellyfinCatalog catalog, CancellationToken stop) =>
        {
            if (await Find(id, catalog) is not { } e) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            if (!Languages.Contains(r.Language)) return Results.BadRequest(new { error = "Nieznany język napisów." });
            try
            {
                var file = await online.DownloadAsync(e, r.FileId, r.Language!, stop);
                await db.MarkSubtitlesAsync(e.Row.Path);
                await events.WriteAsync("information", "library", "Pobrano napisy", file);
                return Results.Ok(new { file, remaining = online.Remaining });
            }
            catch (SubtitleException x) { return Results.BadRequest(new { error = x.Message }); }
        });
        // The best subtitles without asking: for a film, or for the episodes of its series that have none. At most 25 files at once.
        app.MapPost("/api/v1/admin/media/{id:long}/subtitles/auto", async (long id, SubtitleChoice r, OpenSubtitles online, JellyfinCatalog catalog, CancellationToken stop) =>
        {
            if (await Find(id, catalog) is not { } first) return Results.NotFound(new { error = "Tego filmu nie ma już w bibliotece." });
            var language = r.Language ?? "pl";
            if (!Languages.Contains(language)) return Results.BadRequest(new { error = "Nieznany język napisów." });
            int saved = 0, missing = 0;
            string? error = null;
            var quota = false;
            foreach (var e in (first.Series?.Episodes ?? [first]).Where(e => e.Probe?.Streams.Any(s => s.Type == "Subtitle") != true).Take(25))
            {
                if (PlaybackFiles.FindSubtitles(e.Row.Path).Count > 0) { await db.MarkSubtitlesAsync(e.Row.Path); continue; }
                try
                {
                    if ((await online.SearchAsync(e, language, stop)).FirstOrDefault() is not { } best) { missing++; continue; }
                    await events.WriteAsync("information", "library", "Pobrano napisy", await online.DownloadAsync(e, best.FileId, language, stop));
                    await db.MarkSubtitlesAsync(e.Row.Path);
                    saved++;
                }
                catch (SubtitleException x) { error = x.Message; quota = x.Quota; break; }
            }
            return Results.Ok(new { saved, missing, error, stop = quota, remaining = online.Remaining });
        });
    }
}
