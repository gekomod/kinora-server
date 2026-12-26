using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace KINORA.Server;

/// <summary>Local index of IMDb non-commercial datasets. It is a title matching aid,
/// not a source of artwork or plot descriptions.</summary>
public sealed class ImdbCatalog(string dataDir, IHttpClientFactory http, ILogger<ImdbCatalog> log)
{
    // A file of its own: the catalogue is large and can be downloaded again, so it stays out of the backups.
    private readonly string _folder = Path.Combine(dataDir, "imdb"), _db = Path.Combine(dataDir, "imdb", "catalog.db");
    /// <summary>A finished import; the file is renamed only then.</summary>
    public bool Available => File.Exists(_db);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string _status = "not_started";
    private volatile string? _error;
    private volatile string? _currentFile;
    private long _processed;
    private long _titles;
    private long _ratings;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;

    public object Status => new
    {
        status = _status == "not_started" && Available ? "completed" : _status,
        currentFile = _currentFile,
        processedRows = Interlocked.Read(ref _processed),
        titles = Interlocked.Read(ref _titles),
        ratings = Interlocked.Read(ref _ratings),
        startedAt = _startedAt,
        finishedAt = _finishedAt ?? (Available && _status == "not_started" ? File.GetLastWriteTimeUtc(_db) : null),
        error = _error
    };

    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return false;
        _error = null;
        _processed = 0;
        _titles = 0;
        _ratings = 0;
        _startedAt = DateTimeOffset.UtcNow;
        _finishedAt = null;
        _ = Task.Run(async () =>
        {
            try { await ImportAsync(CancellationToken.None); }
            finally { _gate.Release(); }
        });
        return true;
    }

    private async Task ImportAsync(CancellationToken ct)
    {
        try
        {
            _status = "preparing";
            var folder = _folder;
            Directory.CreateDirectory(folder);
            var dbPath = _db + ".new";
            foreach (var old in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(dbPath + old);
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();
            await using (var db = new SqliteConnection(cs))
            {
            await db.OpenAsync(ct);
            await using (var schema = db.CreateCommand())
            {
                schema.CommandText = """
                    PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;
                    CREATE TABLE IF NOT EXISTS imdb_titles(
                      tconst TEXT PRIMARY KEY, title TEXT NOT NULL, original_title TEXT,
                      title_type TEXT, start_year INTEGER, end_year INTEGER,
                      runtime_minutes INTEGER, genres TEXT);
                    CREATE TABLE IF NOT EXISTS imdb_ratings(
                      tconst TEXT PRIMARY KEY, average_rating REAL, num_votes INTEGER);
                    """;
                await schema.ExecuteNonQueryAsync(ct);
            }
            _status = "importing_titles";
            _currentFile = "title.basics.tsv.gz";
            _titles = await DownloadAndImportAsync(db, folder, _currentFile, ImportBasicsAsync, ct);
            _status = "importing_ratings";
            _currentFile = "title.ratings.tsv.gz";
            _ratings = await DownloadAndImportAsync(db, folder, _currentFile, ImportRatingsAsync, ct);
            _currentFile = null;
            // Indexes at the end: filling an indexed table is several times slower.
            await using (var index = db.CreateCommand()) { index.CommandText = "CREATE INDEX ix_imdb_title ON imdb_titles(title COLLATE NOCASE);CREATE INDEX ix_imdb_original_title ON imdb_titles(original_title COLLATE NOCASE);"; index.CommandTimeout = 0; await index.ExecuteNonQueryAsync(ct); }
            }
            SqliteConnection.ClearAllPools();
            File.Move(dbPath, _db, true);
            _status = "completed";
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            _status = "failed";
            log.LogError(ex, "IMDb dataset import failed");
        }
        finally { _finishedAt = DateTimeOffset.UtcNow; }
    }

    private async Task<long> DownloadAndImportAsync(
        SqliteConnection db, string folder, string file,
        Func<SqliteConnection, Stream, CancellationToken, Task<long>> importer,
        CancellationToken ct)
    {
        var path = Path.Combine(folder, file);
        if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(14))
        {
            await ImdbRatings.DownloadAsync(http.CreateClient("imdb"), path, ct);
        }
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        await using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return await importer(db, gzip, ct);
    }

    private async Task<long> ImportBasicsAsync(SqliteConnection db, Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        _ = await reader.ReadLineAsync(ct);
        const int batchSize = 5000;
        var batch = new List<string[]>(batchSize);
        long count = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var p = line.Split('\t');
            if (p.Length < 9 || p[0].Length == 0) continue;
            if (p[1] is not ("movie" or "tvMovie" or "tvSeries" or "tvMiniSeries")) continue;
            batch.Add(p);
            if (batch.Count >= batchSize)
            {
                await SaveBasicsBatchAsync(db, batch, ct);
                count += batch.Count; batch.Clear();
                Interlocked.Exchange(ref _processed, count);
            }
        }
        if (batch.Count > 0) { await SaveBasicsBatchAsync(db, batch, ct); count += batch.Count; }
        Interlocked.Exchange(ref _processed, count);
        return count;
    }

    private static async Task SaveBasicsBatchAsync(SqliteConnection db, List<string[]> rows, CancellationToken ct)
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = """
            INSERT INTO imdb_titles(tconst,title,original_title,title_type,start_year,end_year,runtime_minutes,genres)
            VALUES($id,$title,$original,$type,$year,$end,$runtime,$genres)
            ON CONFLICT(tconst) DO UPDATE SET title=excluded.title, original_title=excluded.original_title,
              title_type=excluded.title_type, start_year=excluded.start_year, end_year=excluded.end_year,
              runtime_minutes=excluded.runtime_minutes, genres=excluded.genres;
            """;
        var id=cmd.Parameters.Add("$id",SqliteType.Text); var title=cmd.Parameters.Add("$title",SqliteType.Text);
        var original=cmd.Parameters.Add("$original",SqliteType.Text); var type=cmd.Parameters.Add("$type",SqliteType.Text);
        var year=cmd.Parameters.Add("$year",SqliteType.Integer); var end=cmd.Parameters.Add("$end",SqliteType.Integer);
        var runtime=cmd.Parameters.Add("$runtime",SqliteType.Integer); var genres=cmd.Parameters.Add("$genres",SqliteType.Text);
        foreach (var p in rows)
        {
            id.Value=p[0]; title.Value=p[2]; original.Value=p[3]; type.Value=p[1];
            year.Value=ParseInt(p[5]); end.Value=ParseInt(p[6]); runtime.Value=ParseInt(p[7]);
            genres.Value=p[8] == "\\N" ? "" : p[8];
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private async Task<long> ImportRatingsAsync(SqliteConnection db, Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        _ = await reader.ReadLineAsync(ct);
        const int batchSize = 5000;
        var batch = new List<(string Id, double Rating, int Votes)>(batchSize);
        long count = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var p=line.Split('\t');
            if (p.Length < 3 || !double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var rating)
                || !int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var votes)) continue;
            batch.Add((p[0], rating, votes));
            if (batch.Count >= batchSize)
            {
                await SaveRatingsBatchAsync(db, batch, ct);
                count += batch.Count; batch.Clear(); Interlocked.Exchange(ref _processed, count);
            }
        }
        if (batch.Count > 0) { await SaveRatingsBatchAsync(db, batch, ct); count += batch.Count; }
        Interlocked.Exchange(ref _processed, count);
        return count;
    }

    private static async Task SaveRatingsBatchAsync(SqliteConnection db, List<(string Id, double Rating, int Votes)> rows, CancellationToken ct)
    {
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = """
            INSERT INTO imdb_ratings(tconst,average_rating,num_votes) VALUES($id,$rating,$votes)
            ON CONFLICT(tconst) DO UPDATE SET average_rating=excluded.average_rating,num_votes=excluded.num_votes;
            """;
        var id=cmd.Parameters.Add("$id",SqliteType.Text); var rating=cmd.Parameters.Add("$rating",SqliteType.Real);
        var votes=cmd.Parameters.Add("$votes",SqliteType.Integer);
        foreach (var row in rows) { id.Value=row.Id; rating.Value=row.Rating; votes.Value=row.Votes; await cmd.ExecuteNonQueryAsync(ct); }
        await tx.CommitAsync(ct);
    }

    private static object ParseInt(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : DBNull.Value;

    public async Task<object> SearchAsync(string title, int? year, CancellationToken ct)
    {
        if (!Available) return new { results = Array.Empty<object>(), error = "Najpierw pobierz katalog IMDb w zakładce Zadania." };
        var cs = new SqliteConnectionStringBuilder { DataSource=_db, Mode=SqliteOpenMode.ReadOnly }.ToString();
        await using var db = new SqliteConnection(cs); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT t.tconst,t.title,t.original_title,t.title_type,t.start_year,t.end_year,t.runtime_minutes,t.genres,
                   r.average_rating,r.num_votes
            FROM imdb_titles t LEFT JOIN imdb_ratings r ON r.tconst=t.tconst
            WHERE (t.title LIKE $prefix OR t.original_title LIKE $prefix OR t.title LIKE $contains)
              AND ($year IS NULL OR t.start_year=$year)
            ORDER BY CASE WHEN lower(t.title)=lower($title) OR lower(t.original_title)=lower($title) THEN 0 ELSE 1 END,
                     COALESCE(r.num_votes,0) DESC LIMIT 20;
            """;
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$prefix", title + "%");
        cmd.Parameters.AddWithValue("$contains", "%" + title + "%");
        cmd.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        var results = new List<object>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            results.Add(new { imdbId=rd.GetString(0), title=rd.GetString(1), originalTitle=rd.GetString(2),
                type=rd.GetString(3), year=rd.IsDBNull(4)?(int?)null:rd.GetInt32(4),
                endYear=rd.IsDBNull(5)?(int?)null:rd.GetInt32(5),
                runtimeMinutes=rd.IsDBNull(6)?(int?)null:rd.GetInt32(6), genres=rd.GetString(7),
                rating=rd.IsDBNull(8)?(double?)null:rd.GetDouble(8), votes=rd.IsDBNull(9)?0:rd.GetInt32(9) });
        return new { results };
    }

    public sealed record Hit(string Id, string Title, int? Year, int? Minutes, string? Genres, double? Rating)
    {
        internal TmdbResult ToResult(bool series) => new(null, null, null, Year, null, Rating, Minutes is { } m ? m + " min" : null, Title, Genres, null, series, Id);
    }

    public async Task<Hit?> ByIdAsync(string id)
    {
        if (!Available) return null;
        await using var db = await OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = Columns + "WHERE t.tconst=$i";
        cmd.Parameters.AddWithValue("$i", id);
        return await ReadAsync(cmd);
    }

    const string Columns = "SELECT t.tconst,t.title,t.start_year,t.runtime_minutes,t.genres,r.average_rating FROM imdb_titles t LEFT JOIN imdb_ratings r ON r.tconst=t.tconst ";
    async Task<SqliteConnection> OpenAsync() { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _db, Mode = SqliteOpenMode.ReadOnly }.ToString()); await db.OpenAsync(); return db; }
    static async Task<Hit?> ReadAsync(SqliteCommand cmd)
    {
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4).Replace(",", ", "), r.IsDBNull(5) ? null : r.GetDouble(5)) : null;
    }

    /// <summary>The best known title with exactly this name and, when given, about this year.</summary>
    public async Task<Hit?> BestAsync(IEnumerable<string> titles, int? year, bool series)
    {
        if (!Available) return null;
        await using var db = await OpenAsync();
        foreach (var title in titles)
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = Columns + $"""
                WHERE (t.title=$t COLLATE NOCASE OR t.original_title=$t COLLATE NOCASE) AND t.title_type IN({(series ? "'tvSeries','tvMiniSeries'" : "'movie','tvMovie'")}) AND ($y IS NULL OR abs(t.start_year-$y)<=1)
                ORDER BY COALESCE(r.num_votes,0) DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$y", (object?)(series ? null : year) ?? DBNull.Value);
            if (await ReadAsync(cmd) is { } hit) return hit;
        }
        return null;
    }
}
