using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace KINORA.Server;

/// <summary>Local index of IMDb non-commercial datasets. It is a title matching aid,
/// not a source of artwork or plot descriptions.</summary>
public sealed class ImdbCatalog(HttpClient http, ILogger<ImdbCatalog> log)
{
    private readonly string _data = Environment.GetEnvironmentVariable("KINORA_DATA_DIR") ?? "/var/lib/kinora";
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
        status = _status,
        currentFile = _currentFile,
        processedRows = Interlocked.Read(ref _processed),
        titles = Interlocked.Read(ref _titles),
        ratings = Interlocked.Read(ref _ratings),
        startedAt = _startedAt,
        finishedAt = _finishedAt,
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
            var folder = Path.Combine(_data, "imdb");
            Directory.CreateDirectory(folder);
            var dbPath = Path.Combine(_data, "kinora.db");
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            }.ToString();
            await using var db = new SqliteConnection(cs);
            await db.OpenAsync(ct);
            await using (var schema = db.CreateCommand())
            {
                schema.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS imdb_titles(
                      tconst TEXT PRIMARY KEY, title TEXT NOT NULL, original_title TEXT,
                      title_type TEXT, start_year INTEGER, end_year INTEGER,
                      runtime_minutes INTEGER, genres TEXT);
                    CREATE TABLE IF NOT EXISTS imdb_ratings(
                      tconst TEXT PRIMARY KEY, average_rating REAL, num_votes INTEGER);
                    CREATE INDEX IF NOT EXISTS ix_imdb_title ON imdb_titles(title COLLATE NOCASE);
                    CREATE INDEX IF NOT EXISTS ix_imdb_original_title ON imdb_titles(original_title COLLATE NOCASE);
                    CREATE INDEX IF NOT EXISTS ix_imdb_year ON imdb_titles(start_year);
                    """;
                await schema.ExecuteNonQueryAsync(ct);
            }
            // Upgrade databases created by KINORA 0.5.0/0.5.1 without deleting any data.
            foreach (var column in new[] { ("title_type", "TEXT"), ("end_year", "INTEGER") })
            {
                await using var check = db.CreateCommand();
                check.CommandText = "PRAGMA table_info(imdb_titles)";
                var exists = false;
                await using (var reader = await check.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct))
                        if (reader.GetString(1) == column.Item1) exists = true;
                if (!exists)
                {
                    await using var alter = db.CreateCommand();
                    alter.CommandText = $"ALTER TABLE imdb_titles ADD COLUMN {column.Item1} {column.Item2}";
                    await alter.ExecuteNonQueryAsync(ct);
                }
            }

            _status = "importing_titles";
            _currentFile = "title.basics.tsv.gz";
            _titles = await DownloadAndImportAsync(db, folder, _currentFile, ImportBasicsAsync, ct);
            _status = "importing_ratings";
            _currentFile = "title.ratings.tsv.gz";
            _ratings = await DownloadAndImportAsync(db, folder, _currentFile, ImportRatingsAsync, ct);
            _currentFile = null;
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
            var temp = path + ".download";
            try
            {
                using var response = await http.GetAsync("https://datasets.imdbws.com/" + file,
                    HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                await using (var body = await response.Content.ReadAsStreamAsync(ct))
                    await body.CopyToAsync(fs, 1024 * 1024, ct);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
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
        var cs = new SqliteConnectionStringBuilder { DataSource=Path.Combine(_data,"kinora.db"), Mode=SqliteOpenMode.ReadOnly }.ToString();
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
}
