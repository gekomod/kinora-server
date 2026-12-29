using System.Text.Json;
using System.Text.RegularExpressions;
using Kinora.Plugins;
using Microsoft.Data.Sqlite;

namespace KINORA.Server;

sealed record AskBody(int TmdbId, bool Series);
sealed record RequestStatus(string? Status);
sealed record RequestSwitch(bool Enabled);
sealed record RequestRow(long Id, long UserId, string User, int TmdbId, bool Series, string Title, int? Year, string? Overview, string? Poster, string Status, string Created);

/// <summary>
/// Films and series that members of the household ask for. "new" waits for the administrator, "accepted" will be added, "rejected" will not,
/// "done" is already in the library: the server closes such a request itself, no matter who added the file.
/// </summary>
sealed class TitleRequests(string connectionString, Database db, IServiceProvider services, JellyfinCatalog catalog, EventLogStore events)
{
    TmdbMetadata Tmdb => services.GetRequiredService<TmdbMetadata>();
    public const int Limit = 10;
    const string Open = "status IN('new','accepted')";
    static readonly HashSet<string> Decisions = ["new", "accepted", "rejected"];
    readonly SemaphoreSlim gate = new(1, 1);
    public event Action<TitleRequest>? Asked;
    /// <summary>True: accepted, false: rejected.</summary>
    public event Action<TitleRequest, bool>? Decided;

    /// <summary>A restored backup may come from before this table, so it is checked every time.</summary>
    async Task<SqliteConnection> ConnectAsync()
    {
        var c = new SqliteConnection(connectionString);
        await c.OpenAsync();
        await Run(c, """
            CREATE TABLE IF NOT EXISTS title_requests(id INTEGER PRIMARY KEY AUTOINCREMENT,user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              tmdb_id INTEGER NOT NULL,series INTEGER NOT NULL,title TEXT NOT NULL,year INTEGER,overview TEXT,poster TEXT,status TEXT NOT NULL,created_utc TEXT NOT NULL,changed_utc TEXT NOT NULL,
              UNIQUE(user_id,tmdb_id,series))
            """);
        return c;
    }

    static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var x = c.CreateCommand(); x.CommandText = sql;
        foreach (var (name, value) in args) x.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return x;
    }
    static async Task<int> Run(SqliteConnection c, string sql, params (string, object?)[] args) { await using var x = Command(c, sql, args); return await x.ExecuteNonQueryAsync(); }
    static string Now => DateTimeOffset.UtcNow.ToString("O");

    public async Task<bool> EnabledAsync() => await db.GetSettingAsync("requests_enabled") != "false" && await Tmdb.IsConfiguredAsync();
    public Task SwitchAsync(bool on) => db.SetSettingAsync("requests_enabled", on ? "true" : "false");

    /// <summary>A title without a TMDB number is recognised by its name and year.</summary>
    static Entry? Find(Snapshot all, int tmdbId, bool series, string title, int? year)
    {
        var name = JellyfinCatalog.Fold(title);
        return (series ? all.Series : all.Movies).FirstOrDefault(e => e.Row.TmdbId is > 0 and var id ? id == tmdbId : JellyfinCatalog.Fold(e.Name) == name && (YearOf(e) is { } known ? known == year : series));
    }

    /// <summary>A film that TMDB did not recognise has its year only in the name of the file or folder. Without any year a film is not matched: it may be another version.</summary>
    static int? YearOf(Entry e) => e.Row.Year ?? (Regex.Match(e.Row.Path, @"[(\[]((?:19|20)\d\d)[)\]]", RegexOptions.RightToLeft) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null);

    /// <summary>Requests of one account, or of all.</summary>
    public async Task<List<RequestRow>> ListAsync(long? user = null)
    {
        var all = await catalog.GetAsync();
        await using var c = await ConnectAsync();
        var list = new List<RequestRow>();
        await using (var x = Command(c, """
            SELECT r.id,r.user_id,COALESCE(NULLIF(u.display_name,''),u.username),r.tmdb_id,r.series,r.title,r.year,r.overview,r.poster,r.status,r.created_utc
            FROM title_requests r JOIN users u ON u.id=r.user_id WHERE ($u IS NULL OR r.user_id=$u) ORDER BY r.id DESC
            """, ("$u", user)))
        await using (var r = await x.ExecuteReaderAsync())
            while (await r.ReadAsync())
                list.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6),
                    r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetString(10)));
        for (var i = 0; i < list.Count; i++)
        {
            var q = list[i];
            if (q.Status is not ("new" or "accepted") || Find(all, q.TmdbId, q.Series, q.Title, q.Year) == null) continue;
            await Run(c, $"UPDATE title_requests SET status='done',changed_utc=$n WHERE id=$i AND {Open}", ("$n", Now), ("$i", q.Id));
            list[i] = q with { Status = "done" };
        }
        return list;
    }

    static string? PosterFile(string? url) => url != null && Regex.Match(url, @"/([A-Za-z0-9_-]+\.(jpg|png|webp))$") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>What the apps show: own requests, with the title to open when this account can see it.</summary>
    public async Task<object> MineAsync(long user, Snapshot visible)
    {
        var mine = await ListAsync(user);
        return new
        {
            Enabled = await EnabledAsync(),
            Left = Math.Max(0, Limit - mine.Count(q => q.Status is "new" or "accepted")),
            Items = mine.Take(40).Select(q => new { q.Id, q.TmdbId, q.Series, q.Title, q.Year, q.Overview, Poster = PosterFile(q.Poster), q.Status, ItemId = q.Status == "done" ? Find(visible, q.TmdbId, q.Series, q.Title, q.Year)?.Id : null })
        };
    }

    /// <summary>Titles known to TMDB that are not in the library.</summary>
    public async Task<object> SearchAsync(long user, string term, CancellationToken cancel)
    {
        term = term.Trim();
        if (term.Length < 2 || term.Length > 100 || !await EnabledAsync()) return new { Items = Array.Empty<object>() };
        JsonElement? answer;
        try { answer = await Tmdb.AskAsync("search/multi?include_adult=false&query=" + Uri.EscapeDataString(term), cancel); }
        catch (PluginException) { return new { Items = Array.Empty<object>() }; }
        var all = await catalog.GetAsync();
        var mine = (await ListAsync(user)).ToDictionary(q => (q.TmdbId, q.Series), q => q.Status);
        var found = new List<object>();
        if (answer is { } a && a.TryGetProperty("results", out var results))
            foreach (var x in results.EnumerateArray())
            {
                string? Str(string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
                if (Str("media_type") is not ("movie" or "tv")) continue;
                var series = Str("media_type") == "tv";
                if (Str(series ? "name" : "title") is not { } title) continue;
                var id = x.GetProperty("id").GetInt32();
                int? year = Str(series ? "first_air_date" : "release_date") is { Length: >= 4 } date && int.TryParse(date[..4], out var y) ? y : null;
                if (Find(all, id, series, title, year) != null) continue;
                found.Add(new { TmdbId = id, Series = series, Title = title, Year = year, Overview = Str("overview"), Poster = PosterFile(Str("poster_path")), Status = mine.GetValueOrDefault((id, series)) });
                if (found.Count == 12) break;
            }
        return new { Items = found };
    }

    /// <summary>Null when the request was accepted, otherwise why not. The title comes from TMDB, not from the app.</summary>
    public async Task<string?> AskAsync(AuthUser user, AskBody body, CancellationToken cancel)
    {
        if (body.TmdbId <= 0) return "Nieprawidłowy tytuł.";
        if (!await EnabledAsync()) return "Prośby są wyłączone.";
        if (await Tmdb.GetByIdAsync(body.TmdbId, body.Series, cancel) is not { } title) return "Nie udało się sprawdzić tytułu w TMDB. Spróbuj ponownie.";
        await gate.WaitAsync(cancel); // two devices of one person must not slip past the limit
        try
        {
            if (Find(await catalog.GetAsync(), body.TmdbId, body.Series, title.LocalizedTitle ?? "", title.Year) != null) return "Ten tytuł jest już w bibliotece.";
            var mine = await ListAsync(user.UserId);
            var old = mine.FirstOrDefault(q => q.TmdbId == body.TmdbId && q.Series == body.Series);
            if (old?.Status is "new" or "accepted") return null;
            if (old?.Status == "rejected") return "Ta prośba została odrzucona.";
            if (mine.Count(q => q.Status is "new" or "accepted") >= Limit) return $"Masz już {Limit} próśb. Poczekaj, aż któraś się spełni, albo wycofaj jedną.";
            await using var c = await ConnectAsync();
            await Run(c, """
                INSERT INTO title_requests(user_id,tmdb_id,series,title,year,overview,poster,status,created_utc,changed_utc)VALUES($u,$t,$s,$n,$y,$o,$p,'new',$d,$d)
                ON CONFLICT(user_id,tmdb_id,series) DO UPDATE SET status='new',created_utc=$d,changed_utc=$d
                """, ("$u", user.UserId), ("$t", body.TmdbId), ("$s", body.Series ? 1 : 0), ("$n", title.LocalizedTitle ?? "?"), ("$y", title.Year), ("$o", title.Overview), ("$p", title.Poster), ("$d", Now));
        }
        finally { gate.Release(); }
        var who = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        await events.WriteAsync("information", "requests", body.Series ? "Prośba o serial" : "Prośba o film", $"{who}: {title.LocalizedTitle}{(title.Year is { } y ? $" ({y})" : "")}");
        Asked?.Invoke(new(who, body.Series ? "series" : "movie", title.LocalizedTitle ?? "?", title.Year, title.Overview, title.Poster, body.TmdbId));
        return null;
    }

    public async Task<bool> WithdrawAsync(long user, long id)
    {
        await using var c = await ConnectAsync();
        return await Run(c, $"DELETE FROM title_requests WHERE id=$i AND user_id=$u AND {Open}", ("$i", id), ("$u", user)) > 0;
    }

    /// <summary>The panel shows one card for a title, whoever asked for it.</summary>
    public async Task<object> AdminAsync()
    {
        var titles = (await ListAsync()).GroupBy(q => (q.TmdbId, q.Series)).Select(g =>
        {
            var one = g.FirstOrDefault(q => q.Status is "new") ?? g.First();
            return new { one.Id, one.TmdbId, one.Series, one.Title, one.Year, one.Overview, one.Poster, one.Status, one.Created, Users = g.Select(q => q.User).Distinct().ToArray() };
        }).ToList();
        return new
        {
            enabled = await db.GetSettingAsync("requests_enabled") != "false", tmdb = await Tmdb.IsConfiguredAsync(), waiting = titles.Count(t => t.Status == "new"),
            items = titles.OrderBy(t => t.Status switch { "new" => 0, "accepted" => 1, _ => 2 }).ThenByDescending(t => t.Created, StringComparer.Ordinal).Take(200)
        };
    }

    /// <summary>Decides about the title for everybody who asked for it.</summary>
    public async Task<bool> DecideAsync(long id, string? status)
    {
        if (status == null || !Decisions.Contains(status)) return false;
        var all = await ListAsync();
        var same = all.Find(q => q.Id == id) is { } one ? all.Where(q => q.TmdbId == one.TmdbId && q.Series == one.Series && q.Status != "done").ToList() : [];
        await using var c = await ConnectAsync();
        var changed = await Run(c, """
            UPDATE title_requests SET status=$s,changed_utc=$n WHERE status<>'done'
              AND (tmdb_id,series)=(SELECT tmdb_id,series FROM title_requests WHERE id=$i)
            """, ("$s", status), ("$n", Now), ("$i", id)) > 0;
        // A second click on the same decision changes nothing, so nobody hears about it.
        if (changed && status != "new" && same.Any(q => q.Status != status))
            Decided?.Invoke(new(string.Join(", ", same.Select(q => q.User).Distinct()), same[0].Series ? "series" : "movie", same[0].Title, same[0].Year, same[0].Overview, same[0].Poster, same[0].TmdbId), status == "accepted");
        return changed;
    }

    public void MapAdmin(WebApplication app)
    {
        var admin = app.MapGroup("/api/v1/admin/requests"); // AdminRoutes lets only administrators in
        admin.MapGet("", async () => Results.Ok(await AdminAsync()));
        admin.MapPut("/settings", async (RequestSwitch body) => { await SwitchAsync(body.Enabled); return Results.Ok(new { enabled = body.Enabled }); });
        admin.MapPut("/{id:long}", async (long id, RequestStatus body) => await DecideAsync(id, body.Status) ? Results.Ok(new { status = body.Status }) : Results.NotFound(new { error = "Nie ma już takiej prośby." }));
    }
}
