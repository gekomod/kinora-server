using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KINORA.Server;

/// <summary>
/// The part of the Jellyfin API used by the Kinora apps (Android, Samsung, LG, Windows, Switch).
/// Files are always served untouched; the server does not transcode.
/// </summary>
static class JellyfinApi
{
    /// <summary>The real format of the file; its name only until the file has been read. TVs choose the decoder by it.</summary>
    static string ContainerOf(Entry e) => e.Probe?.Container is { Length: > 0 } real ? real : Path.GetExtension(e.Row.Path).TrimStart('.').ToLowerInvariant();

    const string CompatibleVersion = "10.10.7";
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null, DictionaryKeyPolicy = null, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly HashSet<string> TextSubtitles = ["subrip", "srt", "ass", "ssa", "webvtt", "vtt", "mov_text", "text"];

    record Login(string? Username, string? Pw);
    record QuickSecret(string? Secret);
    record Report(string? ItemId, long? PositionTicks, bool? IsPaused, string? PlaySessionId);
    record StateUpdate(long? PlaybackPositionTicks, bool? Played, DateTimeOffset? LastPlayedDate);
    sealed class Playing { public required string Session; public required Entry Item; public bool Ended; }

    static IResult Ok(object body) => Results.Json(body, Json);
    static IResult List(IReadOnlyCollection<object> items, int? total = null, int start = 0) => Ok(new { Items = items, TotalRecordCount = total ?? items.Count, StartIndex = start });

    /// <summary>Paths of this API; the server's own panel and /api are left out, so other web pages cannot reach them.</summary>
    static bool IsOurs(PathString path) => new[] { "/System", "/Users", "/UserViews", "/UserItems", "/UserFavoriteItems", "/UserPlayedItems", "/UserImage", "/Items", "/Shows", "/Videos", "/Sessions", "/QuickConnect", "/Kinora", "/MediaSegments", "/LiveTv", "/LiveStreams" }
        .Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    static string? Field(string header, string name)
    {
        var m = Regex.Match(header, $"(?:^|[ ,]){name}=\"?([^\",]*)\"?", RegexOptions.IgnoreCase);
        return m.Success && m.Groups[1].Value.Length > 0 ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
    }
    static string Header(HttpContext c) => c.Request.Headers.Authorization.ToString() is { Length: > 0 } a ? a : c.Request.Headers["X-Emby-Authorization"].ToString();
    static string? Token(HttpContext c) => Field(Header(c), "Token") ?? First(c.Request.Headers["X-Emby-Token"]) ?? First(c.Request.Headers["X-MediaBrowser-Token"]) ?? First(c.Request.Query["ApiKey"]) ?? First(c.Request.Query["api_key"]);
    static string? First(Microsoft.Extensions.Primitives.StringValues v) => string.IsNullOrWhiteSpace(v.ToString()) ? null : v.ToString();

    public static void MapJellyfinApi(this WebApplication app, string dataDir, Database db, IdentityActivityStore identity, EventLogStore events)
    {
        var catalog = app.Services.GetRequiredService<JellyfinCatalog>();
        var transcoder = app.Services.GetRequiredService<Transcoder>();
        var quick = app.Services.GetRequiredService<QuickConnect>();
        var online = app.Services.GetRequiredService<OpenSubtitles>();
        var http = app.Services.GetRequiredService<IHttpClientFactory>();
        var images = Path.Combine(dataDir, "cache", "images");
        var subtitles = Path.Combine(dataDir, "cache", "subtitles");
        var playing = new ConcurrentDictionary<string, Playing>();
        var downloads = new SemaphoreSlim(4);
        var extraction = new SemaphoreSlim(1);

        // TV apps run from their own origin. No cookies are involved, every request carries its token.
        app.Use(async (ctx, next) =>
        {
            if (IsOurs(ctx.Request.Path))
            {
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                if (HttpMethods.IsOptions(ctx.Request.Method))
                {
                    ctx.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type, Range, X-Emby-Token, X-Emby-Authorization, X-MediaBrowser-Token";
                    ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, DELETE, HEAD, OPTIONS";
                    ctx.Response.Headers.AccessControlMaxAge = "86400";
                    ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
                    ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
                ctx.Response.Headers.AccessControlExposeHeaders = "Content-Length, Content-Range, Accept-Ranges";
            }
            await next();
        });

        async Task<string> ServerId()
        {
            if (await db.GetSettingAsync("server_id") is { Length: 32 } id) return id;
            var created = Guid.NewGuid().ToString("N");
            await db.SetSettingAsync("server_id", created);
            return created;
        }
        async Task<object> Info() => new { ServerName = await db.GetSettingAsync("server_name") ?? "KINORA Server", Version = CompatibleVersion, ProductName = "KINORA Server", Id = await ServerId(), StartupWizardCompleted = await db.GetSettingAsync("setup_completed") == "true" };
        async Task<object> UserDto(AuthUser u)
        {
            var limited = await identity.LibrariesOfAsync(u.UserId);
            return new
            {
            Name = u.DisplayName, ServerId = await ServerId(), Id = Ids.User(u.UserId), HasPassword = true, HasConfiguredPassword = true,
            Policy = new { IsAdministrator = false, IsDisabled = false, EnableContentDownloading = true, EnableMediaPlayback = true, EnableContentDeletion = false, EnableAllFolders = limited == null, EnabledFolders = (limited ?? []).Select(Ids.Library), EnableVideoPlaybackTranscoding = false, EnableAudioPlaybackTranscoding = false },
        };
        }

        // --- open to everyone, like in Jellyfin ---
        app.MapGet("/System/Info/Public", async () => Ok(await Info()));
        app.MapMethods("/System/Ping", ["GET", "POST"], () => Ok("KINORA Server"));
        app.MapGet("/Users/Public", () => Ok(Array.Empty<object>())); // logins are not shown to strangers
        static object Quick(QuickConnect.Request q) => new { Authenticated = q.UserId != null, q.Secret, q.Code, DeviceId = "", DeviceName = q.Device, AppName = q.App, AppVersion = q.Version, DateAdded = q.Added };
        app.MapGet("/QuickConnect/Enabled", () => Ok(true));
        app.MapPost("/QuickConnect/Initiate", (HttpContext ctx) =>
        {
            var header = Header(ctx);
            var started = quick.Start(Field(header, "Device") ?? "nieznane urządzenie", Field(header, "Client") ?? "Aplikacja", Field(header, "Version") ?? "", ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", Field(header, "DeviceId"));
            return started == null ? Results.StatusCode(StatusCodes.Status429TooManyRequests) : Ok(Quick(started));
        });
        app.MapGet("/QuickConnect/Connect", (string? secret) => quick.BySecret(secret) is { } q ? Ok(Quick(q)) : Results.NotFound());
        app.MapPost("/Users/AuthenticateWithQuickConnect", async (QuickSecret r) =>
        {
            if (quick.Take(r.Secret) is not { UserId: { } owner } q) return Results.Unauthorized();
            var token = await identity.IssueTokenAsync(owner, "user", $"{q.Address} · {q.App} ({q.Device})", 3650, q.DeviceId);
            if (await identity.AuthenticateAsync(token) is not { } user) return Results.Unauthorized(); // the account was turned off meanwhile
            await events.WriteAsync("information", "auth", "Logowanie z aplikacji kodem", $"Użytkownik: {user.Username}; adres: {q.Address}; {q.App} ({q.Device})");
            return Ok(new { User = await UserDto(user), AccessToken = token, ServerId = await ServerId() });
        });
        app.MapPost("/Users/AuthenticateByName", async (Login r, HttpContext ctx, LoginGuard guard) =>
        {
            if (await guard.EnterAsync(ctx, r.Username) is { } refused) return refused;
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var header = Header(ctx);
            var device = $"{Field(header, "Client") ?? "Aplikacja"} ({Field(header, "Device") ?? "nieznane urządzenie"})";
            // The panel stays out of reach: an app token never has the administrator role.
            var result = await identity.LoginAsync(r.Username ?? "", r.Pw ?? "", ip + " · " + (device.Length > 120 ? device[..120] : device), "user", 3650, Field(header, "DeviceId"));
            if (result.Token is null || result.User is null)
            {
                await events.WriteAsync("warning", "auth", "Nieudana próba logowania", $"Użytkownik: {r.Username}; adres: {ip}; {device}");
                return Results.Unauthorized();
            }
            guard.Passed(ctx, r.Username);
            await events.WriteAsync("information", "auth", "Logowanie z aplikacji", $"Użytkownik: {r.Username}; adres: {ip}; {device}");
            return Ok(new { User = await UserDto(result.User), AccessToken = result.Token, ServerId = await ServerId() });
        });

        // A picture from TMDB, kept on the disk. The caller checks the name.
        async Task<IResult> Picture(string name, int size, CancellationToken cancel)
        {
            var file = Path.Combine(images, $"w{size}-{name}");
            if (!File.Exists(file))
            {
                await downloads.WaitAsync(cancel);
                try
                {
                    if (!File.Exists(file))
                    {
                        Directory.CreateDirectory(images);
                        using var client = http.CreateClient();
                        client.Timeout = TimeSpan.FromSeconds(20);
                        var data = await client.GetByteArrayAsync($"https://image.tmdb.org/t/p/w{size}/{name}", cancel);
                        var part = file + "." + Guid.NewGuid().ToString("N") + ".part";
                        await File.WriteAllBytesAsync(part, data, cancel);
                        File.Move(part, file, true);
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
                finally { downloads.Release(); }
            }
            return new CachedFile(file, Path.GetExtension(name) switch { ".png" => "image/png", ".webp" => "image/webp", ".svg" => "image/svg+xml", _ => "image/jpeg" });
        }

        app.MapMethods("/Items/{id}/Images/{kind}", ["GET", "HEAD"], async (string id, string kind, int? maxWidth, int? fillWidth, int? width, CancellationToken cancel) =>
        {
            var all = await catalog.GetAsync();
            id = Ids.Clean(id);
            var backdrop = kind.Equals("Backdrop", StringComparison.OrdinalIgnoreCase);
            var logo = kind.Equals("Logo", StringComparison.OrdinalIgnoreCase);
            if (!backdrop && !logo && !kind.Equals("Primary", StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
            var url = all.Library(id) is { } library ? logo ? null : library.Cover : !all.ById.TryGetValue(id, out var entry) ? null : logo ? entry.Logo : backdrop ? entry.Row.Backdrop : entry.Type == "Episode" ? entry.Still : entry.Row.Poster;
            // Only TMDB pictures are ever fetched.
            var m = Regex.Match(url ?? "", @"^https://image\.tmdb\.org/t/p/w\d+/([A-Za-z0-9_-]+\.(jpg|png|webp|svg))$");
            if (!m.Success) return Results.NotFound();
            var wanted = maxWidth ?? fillWidth ?? width ?? 500;
            int[] sizes = logo ? [185, 300, 500] : backdrop || entry_is_wide(all, id) ? [300, 780, 1280] : [185, 342, 500, 780];
            return await Picture(m.Groups[1].Value, sizes.FirstOrDefault(s => s >= wanted, sizes[^1]), cancel);

            static bool entry_is_wide(Snapshot s, string id) => s.Library(id) != null || (s.ById.TryGetValue(id, out var e) && e.Type == "Episode");
        });

        // --- everything below needs a signed-in user; the userId parameter is ignored in favour of the token ---
        var api = app.MapGroup("");
        api.AddEndpointFilter(async (c, next) =>
        {
            if (await identity.AuthenticateAsync(Token(c.HttpContext)) is not { } user) return Results.Unauthorized();
            c.HttpContext.Items["user"] = user;
            // Every address with an id is checked here, so nothing outside the allowed libraries can be opened, played or changed.
            if (await identity.LibrariesOfAsync(user.UserId) is { } allowed)
            {
                var mine = (await catalog.GetAsync()).Only(allowed);
                c.HttpContext.Items["catalog"] = mine;
                if (c.HttpContext.GetRouteValue("id") is string id && !mine.ById.ContainsKey(Ids.Clean(id)) && mine.Library(Ids.Clean(id)) == null) return Results.NotFound();
            }
            return await next(c);
        });
        static AuthUser User(HttpContext c) => (AuthUser)c.Items["user"]!;
        async Task<Snapshot> Visible(HttpContext c) => c.Items["catalog"] as Snapshot ?? await catalog.GetAsync();
        async Task<View> Open(HttpContext c) => new(await Visible(c), await catalog.StatesAsync(User(c).UserId));

        api.MapGet("/System/Info", async () => Ok(await Info()));
        api.MapGet("/Users/Me", async (HttpContext c) => { return Ok(await UserDto(User(c))); }); // the braces matter: without them this binds to RequestDelegate and the result is lost
        api.MapPost("/Sessions/Logout", async (HttpContext c) => { await identity.RevokeTokenAsync(Token(c)!); return Results.NoContent(); });

        // Somebody signed in on a phone or a computer lets another device in, always to their own account.
        api.MapPost("/QuickConnect/Authorize", (HttpContext c, string? code) => { if (quick.ByCode(code) is not { } q) return Results.NotFound(); q.UserId = User(c).UserId; return Ok(true); });

        // Intros and closing credits found by a plugin, in the form that Jellyfin has had since 10.10.
        var plugins = app.Services.GetRequiredService<PluginHost>();
        api.MapGet("/MediaSegments/{id}", async (HttpContext c, string id) =>
        {
            if ((await Visible(c)).ById.GetValueOrDefault(Ids.Clean(id)) is not { } entry) return Results.NotFound();
            var types = c.Request.Query["includeSegmentTypes"].SelectMany(t => (t ?? "").Split(',')).Where(t => t != "").ToList();
            var found = new List<object>();
            if (entry.Type == "Episode")
                foreach (var type in (string[])["Intro", "Outro"])
                    if ((types.Count == 0 || types.Contains(type, StringComparer.OrdinalIgnoreCase)) && await plugins.SegmentAsync(entry.Row.Id, entry.Row.Size, type == "Outro") is { } part)
                        found.Add(new { Id = Ids.Tag(type.ToLowerInvariant() + entry.Id) + Ids.Tag(entry.Id), ItemId = entry.Id, Type = type, StartTicks = part.Start, EndTicks = part.End });
            return List(found);
        });

        // Titles the household asks for. Not a part of Jellyfin, so an app must cope with a server that does not have it.
        var requests = app.Services.GetRequiredService<TitleRequests>();
        api.MapGet("/Kinora/Requests", async (HttpContext c) => { return Ok(await requests.MineAsync(User(c).UserId, await Visible(c))); });
        api.MapGet("/Kinora/Requests/Search", async (HttpContext c, string? searchTerm, CancellationToken cancel) => { return Ok(await requests.SearchAsync(User(c).UserId, searchTerm ?? "", cancel)); });
        api.MapPost("/Kinora/Requests", async (HttpContext c, AskBody body, CancellationToken cancel) => await requests.AskAsync(User(c), body, cancel) is { } error ? Results.Json(new { Error = error }, Json, statusCode: StatusCodes.Status409Conflict) : Ok(new { Status = "new" }));
        api.MapDelete("/Kinora/Requests/{request:long}", async (HttpContext c, long request) => await requests.WithdrawAsync(User(c).UserId, request) ? Results.NoContent() : Results.NotFound());
        api.MapGet("/Kinora/Posters/{file}", async (string file, CancellationToken cancel) => Regex.IsMatch(file, @"^[A-Za-z0-9_-]+\.(jpg|png|webp)$") ? await Picture(file, 342, cancel) : Results.NotFound());

        api.MapGet("/UserViews", async (HttpContext c) =>
        {
            var v = await Open(c);
            return List([.. v.All.Libraries.Select(v.Library)]);
        });

        api.MapGet("/Items", async (HttpContext c) =>
        {
            var v = await Open(c);
            string? Q(string name) => First(c.Request.Query[name]);
            int N(string name, int fallback) => int.TryParse(Q(name), out var n) && n >= 0 ? n : fallback;
            var types = (Q("includeItemTypes") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var term = JellyfinCatalog.Fold(Q("searchTerm") ?? "");
            var recursive = Q("recursive")?.ToLowerInvariant() == "true";
            int start = N("startIndex", 0), limit = Math.Min(N("limit", 1000), 1000);

            if (types is ["Person"])
            {
                var names = v.All.Movies.Concat(v.All.Series).SelectMany(e => e.Cast).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => JellyfinCatalog.Fold(n).Contains(term)).Order(StringComparer.OrdinalIgnoreCase).ToList();
                return List([.. names.Skip(start).Take(limit).Select(n => new { Id = Ids.Person(n), Name = n, Type = "Person" })], names.Count, start);
            }

            IEnumerable<Entry> found;
            var parent = Ids.Clean(Q("parentId"));
            if (Q("ids") is { } ids) found = ids.Split(',').Select(i => v.All.ById.GetValueOrDefault(Ids.Clean(i))).OfType<Entry>();
            else if (v.All.Library(parent) is { } library)
            {
                var inside = v.All.Movies.Concat(v.All.Series).Where(e => e.Row.LibraryId == library.Id);
                found = recursive ? inside.SelectMany(Expand) : inside;
            }
            else if (v.All.ById.TryGetValue(parent, out var folder)) found = folder.Type == "Series" && !recursive ? folder.Seasons : folder.Type == "Series" ? folder.Seasons.Concat(folder.Episodes) : folder.Episodes;
            else if (parent != "") return List([]);
            else found = v.All.Movies.Concat(v.All.Series).SelectMany(Expand);

            if (types.Length > 0) found = found.Where(e => types.Contains(e.Type, StringComparer.OrdinalIgnoreCase));
            if (Q("imageTypes")?.Contains("Backdrop") == true) found = found.Where(e => e.Row.Backdrop != null);
            if (Q("personIds") is { } person) { var people = person.Split(',').Select(Ids.Clean).ToHashSet(); found = found.Where(e => e.Cast.Any(n => people.Contains(Ids.Person(n)))); }
            foreach (var filter in (Q("filters") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                found = filter switch
                {
                    "IsFavorite" => found.Where(e => v.State(e).Favorite),
                    "IsPlayed" => found.Where(v.Played),
                    "IsUnplayed" => found.Where(e => !v.Played(e)),
                    "IsResumable" => found.Where(e => e.Type is "Movie" or "Episode" ? v.State(e).PositionTicks > 0 : e.Episodes.Any(x => v.State(x).PositionTicks > 0)),
                    _ => found,
                };
            if (term != "")
                found = found.Select(e => (Entry: e, Rank: Rank(e, term))).Where(x => x.Rank > 0).OrderByDescending(x => x.Rank).ThenBy(x => x.Entry.Type == "Episode").ThenBy(x => x.Entry.Sort, StringComparer.Ordinal).Select(x => x.Entry);

            var sort = (Q("sortBy") ?? "").Split(',')[0];
            var down = Q("sortOrder")?.StartsWith("Desc", StringComparison.OrdinalIgnoreCase) == true;
            IEnumerable<Entry> By<T>(Func<Entry, T> key) => (down ? found.OrderByDescending(key) : found.OrderBy(key)).ThenBy(e => e.Sort, StringComparer.Ordinal);
            found = sort switch
            {
                "Random" => found.OrderBy(_ => Random.Shared.Next()),
                "DateCreated" or "DateLastContentAdded" => By(e => e.Added),
                "PremiereDate" or "ProductionYear" => By(e => e.Row.Year ?? 0),
                "CommunityRating" => By(e => e.Row.Rating ?? 0),
                "DatePlayed" => By(e => v.State(e).LastPlayed ?? ""),
                "SortName" or "Name" => down ? found.OrderByDescending(e => e.Sort, StringComparer.Ordinal) : found.OrderBy(e => e.Sort, StringComparer.Ordinal),
                _ when term == "" && Q("ids") == null => found.OrderBy(e => e.Sort, StringComparer.Ordinal),
                _ => found,
            };
            var list = found.ToList();
            return List([.. list.Skip(start).Take(limit).Select(e => v.Item(e))], list.Count, start);
        });

        api.MapGet("/Items/Suggestions", async (HttpContext c, int? limit) =>
        {
            var v = await Open(c);
            return List([.. v.All.Movies.Concat(v.All.Series).Where(e => e.Row.Poster != null && !v.Played(e)).OrderBy(_ => Random.Shared.Next()).Take(Limit(limit, 20)).Select(e => v.Item(e))]);
        });
        api.MapGet("/Items/Latest", async (HttpContext c, string? parentId, int? limit) =>
        {
            var v = await Open(c);
            var library = v.All.Library(Ids.Clean(parentId));
            return Ok(v.All.Movies.Concat(v.All.Series).Where(e => (library == null || e.Row.LibraryId == library.Id) && !v.Played(e)).OrderByDescending(e => e.Added).Take(Limit(limit, 20)).Select(e => v.Item(e)).ToList());
        });
        api.MapGet("/Items/{id}", async (HttpContext c, string id) =>
        {
            var v = await Open(c);
            if (v.All.Library(Ids.Clean(id)) is { } library) return Ok(v.Library(library));
            if (!v.All.ById.TryGetValue(Ids.Clean(id), out var entry)) return Results.NotFound();
            await EnsureProbe(entry);
            return Ok(v.Item(entry, true));
        });
        api.MapGet("/Items/{id}/Similar", async (HttpContext c, string id, int? limit) =>
        {
            var v = await Open(c);
            if (!v.All.ById.TryGetValue(Ids.Clean(id), out var entry)) return Results.NotFound();
            var genres = entry.Genres;
            var pool = entry.Type == "Movie" ? v.All.Movies : v.All.Series;
            return List([.. pool.Where(e => e.Row.TmdbId != entry.Row.TmdbId || e.Row.TmdbId == null && e.Id != entry.Id).Select(e => (Entry: e, Common: e.Genres.Count(g => genres.Contains(g)))).Where(x => x.Common > 0)
                .OrderByDescending(x => x.Common).ThenByDescending(x => x.Entry.Row.Rating ?? 0).Take(Limit(limit, 12)).Select(x => v.Item(x.Entry))]);
        });
        api.MapGet("/Items/{id}/LocalTrailers", () => Ok(Array.Empty<object>()));
        api.MapGet("/Items/{id}/RemoteSearch/Subtitles/{language}", async (string id, string language, CancellationToken cancel) =>
        {
            if (await FileOf(id) is not { } e || !await online.IsConfiguredAsync()) return Ok(Array.Empty<object>());
            var two = language.ToLowerInvariant() switch { "pol" or "pl" => "pl", "ger" or "deu" or "de" => "de", _ => "en" };
            try
            {
                return Ok((await online.SearchAsync(e, two, cancel)).Take(30).Select(s => new
                {
                    Id = $"{two}-{s.FileId}", s.Name, ProviderName = "OpenSubtitles", Format = "srt", ThreeLetterISOLanguageName = View.Three(two), DownloadCount = s.Downloads,
                    IsHashMatch = s.HashMatch, s.HearingImpaired, MachineTranslated = s.Machine, Forced = false
                }));
            }
            catch (SubtitleException x) { await events.WriteAsync("warning", "library", "Szukanie napisów nie powiodło się", x.Message); return Ok(Array.Empty<object>()); }
        });
        api.MapPost("/Items/{id}/RemoteSearch/Subtitles/{subtitle}", async (HttpContext c, string id, string subtitle, CancellationToken cancel) =>
        {
            var m = Regex.Match(subtitle, @"^(pl|en|de)-(\d{1,15})$");
            if (!m.Success || await FileOf(id) is not { } e) return Results.NotFound();
            try
            {
                var file = await online.DownloadAsync(e, long.Parse(m.Groups[2].Value), m.Groups[1].Value, cancel);
                await db.MarkSubtitlesAsync(e.Row.Path);
                await events.WriteAsync("information", "library", "Pobrano napisy", $"{User(c).Username}: {file}");
                return Results.NoContent();
            }
            catch (SubtitleException x) { await events.WriteAsync("warning", "library", "Pobieranie napisów nie powiodło się", x.Message); return Results.StatusCode(StatusCodes.Status502BadGateway); }
        });
        api.MapGet("/LiveTv/Channels", () => List([]));
        api.MapPost("/LiveStreams/Close", () => Results.NoContent());
        api.MapDelete("/Videos/ActiveEncodings", async (HttpContext c, string? playSessionId) => { await transcoder.CloseAsync(playSessionId, User(c).UserId); return Results.NoContent(); });

        api.MapGet("/Shows/{id}/Seasons", async (HttpContext c, string id) =>
        {
            var v = await Open(c);
            return v.All.ById.TryGetValue(Ids.Clean(id), out var e) && e.Type == "Series" ? List([.. e.Seasons.OrderBy(s => s.Number == 0).ThenBy(s => s.Number).Select(s => v.Item(s))]) : Results.NotFound();
        });
        api.MapGet("/Shows/{id}/Episodes", async (HttpContext c, string id, string? seasonId, int? season, int? startIndex, int? limit) =>
        {
            var v = await Open(c);
            if (!v.All.ById.TryGetValue(Ids.Clean(id), out var e) || e.Type != "Series") return Results.NotFound();
            var list = e.Episodes.Where(x => (seasonId == null || x.Season!.Id == Ids.Clean(seasonId)) && (season == null || x.SeasonNumber == season)).ToList();
            return List([.. list.Skip(startIndex ?? 0).Take(limit ?? int.MaxValue).Select(x => v.Item(x))], list.Count, startIndex ?? 0);
        });
        api.MapGet("/Shows/NextUp", async (HttpContext c, string? seriesId, int? limit) =>
        {
            var v = await Open(c);
            if (seriesId != null) return List(v.All.ById.TryGetValue(Ids.Clean(seriesId), out var e) && v.Next(e, true) is { } one ? [v.Item(one)] : []);
            return List([.. v.All.Series.Where(s => s.Episodes.Any(v.Played)).OrderByDescending(s => s.Episodes.Max(x => v.State(x).LastPlayed ?? "")).Select(s => v.Next(s, false)).OfType<Entry>().Take(Limit(limit, 20)).Select(x => v.Item(x))]);
        });

        api.MapGet("/UserItems/Resume", async (HttpContext c, int? limit) =>
        {
            var v = await Open(c);
            return List([.. v.All.ById.Values.Where(e => e.Type is "Movie" or "Episode" && v.State(e).PositionTicks > 0).OrderByDescending(e => v.State(e).LastPlayed ?? "").Take(Limit(limit, 20)).Select(e => v.Item(e))]);
        });
        async Task<IResult> Change(HttpContext c, string id, Func<long, Entry, Dictionary<string, UserState>, Task> change)
        {
            var v = await Open(c);
            if (!v.All.ById.TryGetValue(Ids.Clean(id), out var entry)) return Results.NotFound();
            await change(User(c).UserId, entry, v.States);
            return Ok(new View(v.All, await catalog.StatesAsync(User(c).UserId)).Data(entry));
        }
        static IEnumerable<string> Files(Entry e) => e.Type is "Movie" or "Episode" ? [e.StateKey] : e.Episodes.Select(x => x.StateKey);
        api.MapPost("/UserFavoriteItems/{id}", (HttpContext c, string id) => Change(c, id, (user, e, _) => catalog.SetFavoriteAsync(user, e.StateKey, true)));
        api.MapDelete("/UserFavoriteItems/{id}", (HttpContext c, string id) => Change(c, id, (user, e, _) => catalog.SetFavoriteAsync(user, e.StateKey, false)));
        api.MapPost("/UserPlayedItems/{id}", (HttpContext c, string id) => Change(c, id, (user, e, _) => catalog.SetStateAsync(user, Files(e), true, 0, DateTimeOffset.UtcNow)));
        api.MapDelete("/UserPlayedItems/{id}", (HttpContext c, string id) => Change(c, id, (user, e, _) => catalog.SetStateAsync(user, Files(e), false, 0, null)));
        api.MapPost("/UserItems/{id}/UserData", (HttpContext c, string id, StateUpdate r) => Change(c, id, (user, e, states) =>
        {
            var old = states.GetValueOrDefault(e.StateKey);
            var (played, position) = r.PlaybackPositionTicks is { } ticks ? Progress(e, ticks) : (false, old?.PositionTicks ?? 0);
            return catalog.SetStateAsync(user, Files(e), r.Played ?? (played || old?.Played == true), position, r.LastPlayedDate ?? DateTimeOffset.UtcNow);
        }));

        // --- files ---
        async Task<Entry?> FileOf(string id) => (await catalog.GetAsync()).ById.GetValueOrDefault(Ids.Clean(id)) is { Type: "Movie" or "Episode" } e && File.Exists(e.Row.Path) ? e : null;
        async Task EnsureProbe(Entry e)
        {
            if (e.Probe is { } known && !FileDetails.Outdated(known) || e.Type is not ("Movie" or "Episode")) return;
            e.Probe = await FileDetails.ReadAsync(e.Row.Path);
            if (e.Probe.Duration > 0) e.Ticks = (long)(e.Probe.Duration * JellyfinCatalog.TicksPerSecond);
            await catalog.SaveProbeAsync(e.Row.Id, e.Probe);
        }
        async Task<IResult> Stream(string id) => await FileOf(id) is { } e ? Results.File(e.Row.Path, PlaybackFiles.ContentType("." + ContainerOf(e)), enableRangeProcessing: true) : Results.NotFound();
        api.MapMethods("/Videos/{id}/stream", ["GET", "HEAD"], Stream);
        api.MapMethods("/Videos/{id}/stream.{container}", ["GET", "HEAD"], (string id, string container) => Stream(id));
        api.MapGet("/Items/{id}/Download", async (string id) => await FileOf(id) is { } e ? Results.File(e.Row.Path, "application/octet-stream", Path.GetFileName(e.Row.Path), enableRangeProcessing: true) : Results.NotFound());
        api.MapPost("/Items/{id}/PlaybackInfo", async (HttpContext c, string id) =>
        {
            if (await FileOf(id) is not { } e) return Results.NotFound();
            await EnsureProbe(e);
            var source = View.Source(e);
            TranscodeRequest? wish = null;
            try { using var body = await JsonDocument.ParseAsync(c.Request.Body); wish = TranscodeRequest.Parse(body.RootElement); } catch (JsonException) { /* no body: the original file */ }
            if (wish == null) return Ok(new { MediaSources = new[] { source }, PlaySessionId = Guid.NewGuid().ToString("N") });
            var header = Header(c);
            var (job, refusal) = await transcoder.OpenAsync(e, wish, User(c).UserId, User(c).UserId + "|" + (Field(header, "DeviceId") ?? Token(c)), Field(header, "Device") ?? "Aplikacja Kinora");
            if (job == null)
            {
                await events.WriteAsync("warning", "transcoding", "Nie przetworzono filmu", $"{e.Name}: {refusal}");
                return Ok(new { MediaSources = new[] { source }, PlaySessionId = Guid.NewGuid().ToString("N"), ErrorCode = "NoCompatibleStream" });
            }
            source["TranscodingUrl"] = $"/Videos/{e.Id}/transcode/{job.Id}/main.m3u8?ApiKey={Uri.EscapeDataString(Token(c)!)}";
            source["TranscodingSubProtocol"] = "hls";
            source["TranscodingContainer"] = "ts";
            return Ok(new { MediaSources = new[] { source }, PlaySessionId = job.Id });
        });
        api.MapMethods("/Videos/{id}/transcode/{session}/main.m3u8", ["GET", "HEAD"], (HttpContext c, string id, string session) =>
        {
            if (transcoder.Find(session, User(c).UserId) is not { } job) return Results.NotFound();
            c.Response.Headers.CacheControl = "no-store";
            return Results.Text(Transcoder.Playlist(job, Token(c)!), "application/vnd.apple.mpegurl");
        });
        api.MapGet("/Videos/{id}/transcode/{session}/{number:int}.ts", async (HttpContext c, string id, string session, int number) =>
        {
            if (transcoder.Find(session, User(c).UserId) is not { } job) return Results.NotFound();
            try
            {
                var file = await transcoder.SegmentAsync(job, number, c.RequestAborted);
                if (file == null) return Results.NotFound();
                return file == "" ? Results.Bytes([], "video/mp2t") : Results.File(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, true), "video/mp2t", enableRangeProcessing: true);
            }
            catch (FileNotFoundException) { return Results.NotFound(); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
        });

        // Only the text around one place of the film. Taking all of it means reading the whole file, which starves the film being watched.
        async Task<string?> SubtitlePart(Entry e, int index, double from, double length, CancellationToken cancel)
        {
            var clock = e.Probe!.Streams.FirstOrDefault(s => s.Type == "Audio") ?? e.Probe.Streams.FirstOrDefault(s => s.Type == "Video");
            if (clock == null) return null;
            static string Number(double n) => n.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(subtitles);
            var list = Path.Combine(subtitles, Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                // Text is sparse: FFmpeg would read on until the next line, however far it is. The sound copied to nowhere marks the end, a little later because streams are not in step.
                await File.WriteAllTextAsync(list, $"ffconcat version 1.0\nfile '{e.Row.Path.Replace("'", "'\\''")}'\ninpoint {Number(from)}\noutpoint {Number(from + length + 3)}\n", cancel);
                var (code, text, error) = await LowPriority.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-nostdin", "-copyts", "-f", "concat", "-safe", "0", "-i", list,
                    "-map", "0:" + index, "-c:s", "srt", "-avoid_negative_ts", "disabled", "-output_ts_offset", Number(from), "-f", "srt", "pipe:1",
                    "-map", "0:" + clock.Index, "-c", "copy", "-f", "null", "-"], TimeSpan.FromSeconds(60), cancel);
                if (code == 0) return text;
                app.Logger.LogWarning("Nie udało się wyjąć fragmentu napisów, czytam cały plik: {Error}", error.Trim());
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { app.Logger.LogWarning("Wyjmowanie fragmentu napisów trwało zbyt długo"); }
            finally { File.Delete(list); }
            return null;
        }

        async Task<IResult> Subtitle(string id, int index, string ext, CancellationToken cancel, double? start = null, double? length = null)
        {
            if (await FileOf(id) is not { } e) return Results.NotFound();
            ext = ext.ToLowerInvariant();
            string text, from;
            if (index >= View.ExternalSubtitles)
            {
                var files = PlaybackFiles.FindSubtitles(e.Row.Path);
                if (index - View.ExternalSubtitles >= files.Count) return Results.NotFound();
                var path = files[index - View.ExternalSubtitles].Path;
                from = Path.GetExtension(path).ToLowerInvariant();
                text = PlaybackFiles.Decode(await File.ReadAllBytesAsync(path, cancel));
            }
            else
            {
                await EnsureProbe(e);
                if (e.Probe!.Streams.FirstOrDefault(s => s.Index == index) is not { Type: "Subtitle" } wanted || !TextSubtitles.Contains(wanted.Codec ?? "")) return Results.NotFound();
                string FileFor(int i) => Path.Combine(subtitles, $"{e.Row.Id}-{e.Row.Modified.Ticks}-{i}.srt");
                if (start is >= 0 and < 1e6 && ext == "vtt" && !File.Exists(FileFor(index)) && await SubtitlePart(e, index, start.Value, Math.Clamp(length ?? 60, 5, 300), cancel) is { } part)
                    // The note tells the app to ask for the next part; without it the answer is the whole text.
                    return Results.Text("WEBVTT\n\nNOTE part" + PlaybackFiles.ToWebVtt(part, ".srt")["WEBVTT".Length..], "text/vtt; charset=utf-8", Encoding.UTF8);
                if (!File.Exists(FileFor(index)))
                {
                    await extraction.WaitAsync(cancel);
                    try
                    {
                        // The whole file has to be read anyway, so all text tracks are taken in one go. A client that leaves does not waste the work.
                        if (!File.Exists(FileFor(index)))
                        {
                            Directory.CreateDirectory(subtitles);
                            var tracks = e.Probe.Streams.Where(s => s.Type == "Subtitle" && TextSubtitles.Contains(s.Codec ?? "")).Select(s => s.Index).ToList();
                            string[] args = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", e.Row.Path, .. tracks.SelectMany(i => new[] { "-map", "0:" + i, "-c:s", "srt", "-f", "srt", FileFor(i) + ".part" })];
                            await LowPriority.RunAsync("ffmpeg", args, TimeSpan.FromMinutes(10));
                            foreach (var i in tracks.Where(i => File.Exists(FileFor(i) + ".part"))) File.Move(FileFor(i) + ".part", FileFor(i), true);
                        }
                    }
                    catch (Exception x) when (x is OperationCanceledException or InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
                    finally { extraction.Release(); }
                    if (!File.Exists(FileFor(index))) return Results.NotFound();
                }
                from = ".srt";
                text = await File.ReadAllTextAsync(FileFor(index), cancel);
            }
            if ("." + ext != from && !(ext == "ass" && from == ".ssa"))
            {
                text = PlaybackFiles.ToWebVtt(text, from);
                if (ext != "vtt") text = PlaybackFiles.VttToSrt(text);
            }
            return Results.Text(text, ext == "vtt" ? "text/vtt; charset=utf-8" : "text/plain; charset=utf-8", Encoding.UTF8);
        }
        api.MapGet("/Videos/{id}/{source}/Subtitles/{index:int}/Stream.{ext}", (string id, string source, int index, string ext, double? from, double? length, CancellationToken cancel) => Subtitle(id, index, ext, cancel, from, length));
        api.MapGet("/Videos/{id}/{source}/Subtitles/{index:int}/{start:long}/Stream.{ext}", (string id, string source, int index, long start, string ext, double? from, double? length, CancellationToken cancel) => Subtitle(id, index, ext, cancel, from, length));

        // --- playback reports: position for "continue watching" and the live view in the panel ---
        async Task<IResult> Reported(HttpContext c, Report r, string kind)
        {
            var user = User(c).UserId;
            var header = Header(c);
            var key = user + "|" + (Field(header, "DeviceId") ?? Token(c));
            if (!(await Visible(c)).ById.TryGetValue(Ids.Clean(r.ItemId), out var entry) || entry.Type is not ("Movie" or "Episode")) return Results.NoContent();
            if (kind == "stop") await transcoder.CloseAsync(r.PlaySessionId, user); else transcoder.Touch(r.PlaySessionId, user); // a paused film asks for no segments
            var ticks = Math.Max(0, r.PositionTicks ?? 0);
            double seconds = ticks / (double)JellyfinCatalog.TicksPerSecond, length = (entry.Ticks ?? 0) / (double)JellyfinCatalog.TicksPerSecond;
            var (watched, position) = Progress(entry, ticks);
            playing.TryGetValue(key, out var now);

            if (now != null && (kind == "start" || now.Item.Id != entry.Id))
            {
                if (!now.Ended) await identity.StopSessionAsync(now.Session, user, 0, (now.Item.Ticks ?? 0) / (double)JellyfinCatalog.TicksPerSecond, false);
                playing.TryRemove(key, out _);
                now = null;
            }
            if (now == null && kind != "stop")
            {
                var device = Field(header, "Device") ?? "Aplikacja Kinora";
                var type = device.Contains("TV", StringComparison.OrdinalIgnoreCase) ? "tv" : device.Contains("Switch") ? "console" : "app";
                var session = await identity.StartSessionAsync(user, entry.Row.Id, device, type, Field(header, "Client") ?? "Kinora", Field(header, "Version"), c.Connection.RemoteIpAddress?.ToString() ?? "unknown", "Kinora");
                playing[key] = now = new Playing { Session = session, Item = entry };
            }
            if (kind == "stop")
            {
                if (playing.TryRemove(key, out var last) && !last.Ended) await identity.StopSessionAsync(last.Session, user, seconds, length, watched);
            }
            else if (!now!.Ended)
            {
                var video = entry.Probe?.Streams.FirstOrDefault(s => s.Type == "Video")?.Codec;
                var audio = entry.Probe?.Streams.FirstOrDefault(s => s.Type == "Audio")?.Codec;
                double? rate = length > 0 ? Math.Round(entry.Row.Size * 8 / length / 1000) : null;
                // Ended in the panel: stays closed until the app starts playback again.
                if (!await identity.HeartbeatAsync(now.Session, user, new PlaybackHeartbeat(seconds, length, r.IsPaused == true ? "paused" : "playing", rate, video, audio, r.PlaySessionId != null && transcoder.Find(r.PlaySessionId, user) != null ? "transcode" : "direct"))) now.Ended = true;
            }
            var old = (await catalog.StatesAsync(user)).GetValueOrDefault(entry.StateKey);
            // The first report comes with the resume point; it must not clear a position or the watched mark.
            if (kind != "start" || position > 0) await catalog.SetStateAsync(user, [entry.StateKey], watched || (old?.Played == true && position == 0), position, DateTimeOffset.UtcNow);
            return Results.NoContent();
        }
        api.MapPost("/Sessions/Playing", (HttpContext c, Report r) => Reported(c, r, "start"));
        api.MapPost("/Sessions/Playing/Progress", (HttpContext c, Report r) => Reported(c, r, "progress"));
        api.MapPost("/Sessions/Playing/Stopped", (HttpContext c, Report r) => Reported(c, r, "stop"));
        api.MapPost("/Sessions/Capabilities/Full", () => Results.NoContent());
    }

    static int Limit(int? value, int fallback) => Math.Clamp(value ?? fallback, 0, 500);
    static IEnumerable<Entry> Expand(Entry e) => e.Type == "Series" ? [e, .. e.Seasons, .. e.Episodes] : [e];

    static int Rank(Entry e, string term)
    {
        var name = JellyfinCatalog.Fold(e.Name);
        if (name == term) return 4;
        if (name.StartsWith(term)) return 3;
        if (name.Contains(term)) return 2;
        return e.Type is "Movie" or "Series" && JellyfinCatalog.Fold(e.Row.SeriesTitle ?? Path.GetFileNameWithoutExtension(e.Row.Path).Replace('.', ' ')).Contains(term) ? 1 : 0;
    }

    /// <summary>Jellyfin's rule: under 5% does not count as started, over 90% counts as watched.</summary>
    static (bool Watched, long Position) Progress(Entry e, long ticks) => e.Ticks is not > 0 ? (false, ticks) : ticks >= e.Ticks * 0.9 ? (true, 0) : ticks < e.Ticks * 0.05 ? (false, 0) : (false, ticks);

    sealed class CachedFile(string path, string type) : IResult
    {
        public Task ExecuteAsync(HttpContext c) { c.Response.Headers.CacheControl = "public,max-age=86400"; return Results.File(path, type, lastModified: File.GetLastWriteTimeUtc(path)).ExecuteAsync(c); }
    }

    /// <summary>The library as one user sees it, in Jellyfin's shape.</summary>
    sealed class View(Snapshot all, Dictionary<string, UserState> states)
    {
        public const int ExternalSubtitles = 1000;
        static readonly UserState None = new(false, false, 0, null);
        public Snapshot All => all;
        public Dictionary<string, UserState> States => states;
        public UserState State(Entry e) => states.GetValueOrDefault(e.StateKey, None);
        public bool Played(Entry e) => e.Type is "Movie" or "Episode" ? State(e).Played : e.Episodes.All(x => State(x).Played);

        /// <summary>Where to go on with a series: the started episode, or the first unwatched one after the last watched.</summary>
        public Entry? Next(Entry series, bool resumable)
        {
            var list = series.Episodes.Where(e => e.SeasonNumber != 0).ToList();
            if (list.Count == 0) list = series.Episodes;
            var last = list.Where(e => State(e).LastPlayed != null && (Played(e) || State(e).PositionTicks > 0)).MaxBy(e => State(e).LastPlayed);
            if (last != null && !Played(last)) return resumable ? last : null; // already in "continue watching"
            var next = list.Skip(last == null ? 0 : list.IndexOf(last) + 1).FirstOrDefault(e => !Played(e));
            return next != null && !resumable && State(next).PositionTicks > 0 ? null : next;
        }

        public object Library(LibraryRow l)
        {
            var o = new Dictionary<string, object>
            {
                ["Id"] = Ids.Library(l.Id), ["Name"] = l.Name, ["Type"] = "CollectionFolder", ["IsFolder"] = true,
                ["CollectionType"] = l.Type.ToLowerInvariant() switch { "movies" => "movies", "series" or "tv" => "tvshows", _ => "mixed" },
                ["ImageTags"] = l.Cover == null ? new Dictionary<string, string>() : new() { ["Primary"] = Ids.Tag(l.Cover) }, ["BackdropImageTags"] = Array.Empty<string>(),
            };
            return o;
        }

        public Dictionary<string, object> Data(Entry e)
        {
            var s = State(e);
            var data = new Dictionary<string, object> { ["PlaybackPositionTicks"] = s.PositionTicks, ["Played"] = Played(e), ["IsFavorite"] = s.Favorite, ["PlayCount"] = Played(e) ? 1 : 0, ["Key"] = e.StateKey, ["ItemId"] = e.Id };
            if (s.LastPlayed != null) data["LastPlayedDate"] = s.LastPlayed;
            if (e.Ticks is > 0 and var length && s.PositionTicks > 0) data["PlayedPercentage"] = Math.Round(s.PositionTicks * 100.0 / length, 1);
            if (e.Type is "Series" or "Season") data["UnplayedItemCount"] = e.Episodes.Count(x => !Played(x));
            return data;
        }

        public object Item(Entry e, bool full = false)
        {
            var o = new Dictionary<string, object>();
            void Set(string key, object? value) { if (value != null) o[key] = value; }
            Set("Id", e.Id); Set("Name", e.Name); Set("Type", e.Type); Set("SortName", e.Sort);
            Set("IsFolder", e.Type is "Series" or "Season"); Set("MediaType", e.Type is "Movie" or "Episode" ? "Video" : null);
            Set("Overview", e.Overview); Set("ProductionYear", e.Row.Year); Set("CommunityRating", e.Row.Rating is > 0 and var rating ? Math.Round(rating, 1) : null);
            if (e.Type is "Movie" or "Series") Set("ProviderIds", new Dictionary<string, string?> { ["Tmdb"] = e.Row.TmdbId?.ToString(), ["Imdb"] = e.Row.ImdbId }.Where(p => p.Value != null).ToDictionary());
            Set("RunTimeTicks", e.Ticks); Set("Genres", e.Genres);
            Set("DateCreated", e.Added.ToString("O", CultureInfo.InvariantCulture));
            if (e.Type == "Series") { Set("DateLastMediaAdded", e.Added.ToString("O", CultureInfo.InvariantCulture)); Set("ChildCount", e.Seasons.Count); Set("RecursiveItemCount", e.Episodes.Count); }
            Set("IndexNumber", e.Number); Set("ParentIndexNumber", e.SeasonNumber);
            if (e.Series is { } series)
            {
                Set("SeriesId", series.Id); Set("SeriesName", series.Name); Set("SeasonId", e.Season?.Id); Set("SeasonName", e.Season?.Name); Set("ParentId", (e.Season ?? series).Id);
                if (series.Row.Backdrop != null) { Set("ParentBackdropItemId", series.Id); Set("ParentBackdropImageTags", new[] { Ids.Tag(series.Row.Backdrop) }); }
                if (series.Logo != null) { Set("ParentLogoItemId", series.Id); Set("ParentLogoImageTag", Ids.Tag(series.Logo)); }
                if (series.Row.Poster != null) Set("SeriesPrimaryImageTag", Ids.Tag(series.Row.Poster));
            }
            else Set("ParentId", Ids.Library(e.Row.LibraryId));
            var poster = e.Type == "Episode" ? e.Still : e.Row.Poster;
            var tags = new Dictionary<string, string>();
            if (poster != null) tags["Primary"] = Ids.Tag(poster);
            if (e.Logo != null) tags["Logo"] = Ids.Tag(e.Logo);
            Set("ImageTags", tags);
            Set("BackdropImageTags", e.Series != null || e.Row.Backdrop == null ? Array.Empty<string>() : [Ids.Tag(e.Row.Backdrop)]);
            Set("UserData", Data(e));
            if (e.Type is "Movie" or "Episode") Set("MediaSources", new[] { Source(e) });
            if (full) Set("People", e.Cast.Select(n => new { Id = Ids.Person(n), Name = n, Type = "Actor" }).ToArray());
            return o;
        }

        public static Dictionary<string, object> Source(Entry e)
        {
            var streams = (e.Probe?.Streams ?? []).Select(s => Track(s)).ToList();
            var number = ExternalSubtitles;
            foreach (var f in PlaybackFiles.FindSubtitles(e.Row.Path))
                streams.Add(new Dictionary<string, object>
                {
                    ["Index"] = number++, ["Type"] = "Subtitle", ["IsExternal"] = true, ["IsTextSubtitleStream"] = true, ["SupportsExternalStream"] = true, ["IsDefault"] = false, ["IsForced"] = f.Label.Contains("wymuszone"),
                    ["Codec"] = Path.GetExtension(f.Path).ToLowerInvariant() switch { ".srt" => "subrip", ".vtt" => "webvtt", var x => x[1..] }, ["Language"] = Three(f.Language) ?? "und", ["DisplayTitle"] = f.Label, ["Path"] = f.Path,
                });
            var o = new Dictionary<string, object>
            {
                ["Id"] = e.Id, ["Name"] = Path.GetFileNameWithoutExtension(e.Row.Path), ["Type"] = "Default", ["Protocol"] = "File", ["Container"] = ContainerOf(e), ["Size"] = e.Row.Size,
                ["SupportsDirectPlay"] = true, ["SupportsDirectStream"] = true, ["SupportsTranscoding"] = true, ["MediaStreams"] = streams,
            };
            if (e.Ticks is > 0 and var length) { o["RunTimeTicks"] = length; o["Bitrate"] = (long)(e.Row.Size * 8.0 * JellyfinCatalog.TicksPerSecond / length); }
            return o;
        }

        static Dictionary<string, object> Track(ProbeStream s)
        {
            var o = new Dictionary<string, object> { ["Index"] = s.Index, ["Type"] = s.Type, ["IsExternal"] = false, ["IsDefault"] = s.Default, ["IsForced"] = s.Forced, ["DisplayTitle"] = TrackTitle(s) };
            void Set(string key, object? value) { if (value != null) o[key] = value; }
            Set("Codec", s.Codec); Set("Language", Three(s.Language)); Set("Title", s.Title); Set("Profile", s.Profile);
            Set("Width", s.Width); Set("Height", s.Height); Set("VideoRangeType", s.Range); Set("BitDepth", s.BitDepth); Set("UnevenFrames", s.Uneven == true ? true : null); Set("Channels", s.Channels); Set("ChannelLayout", s.Layout);
            if (s.Type == "Subtitle") { var text = TextSubtitles.Contains(s.Codec ?? ""); o["IsTextSubtitleStream"] = text; o["SupportsExternalStream"] = text; }
            return o;
        }

        static string TrackTitle(ProbeStream s)
        {
            var language = s.Language == null ? null : PlaybackFiles.LanguageName(s.Language.ToLowerInvariant());
            if (s.Type == "Video") return string.Join(" ", new[] { s.Height is { } h ? h + "p" : null, s.Codec?.ToUpperInvariant(), s.Range }.OfType<string>());
            var codec = s.Type != "Audio" ? null : s.Codec switch { "ac3" => "Dolby Digital", "eac3" => "Dolby Digital+", "truehd" => "TrueHD", "dts" => s.Profile ?? "DTS", var x => x?.ToUpperInvariant() };
            if (s.Profile?.Contains("Atmos") == true) codec += " Atmos";
            var layout = s.Channels switch { 1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", _ => null };
            return string.Join(" · ", new[] { language, s.Title == language ? null : s.Title, codec, s.Type == "Audio" ? layout : null, s.Forced ? "wymuszone" : null }.OfType<string>().Where(x => x.Length > 0)) is { Length: > 0 } text ? text : s.Type == "Audio" ? "Dźwięk" : "Napisy";
        }

        /// <summary>The apps compare three-letter codes.</summary>
        public static string? Three(string? code) => code?.ToLowerInvariant() switch { "pl" => "pol", "en" => "eng", "de" or "deu" => "ger", "fr" or "fra" => "fre", "es" => "spa", "it" => "ita", "ja" => "jpn", "uk" => "ukr", "ru" => "rus", "pt" => "por", "nl" => "dut", var x => x };
    }
}
