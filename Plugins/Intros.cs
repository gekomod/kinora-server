using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Kinora.Plugins;
using Microsoft.Data.Sqlite;

namespace KINORA.Server;

/// <summary>Where the intro and the closing credits of an episode are, as a plugin found them. The apps get it only while that plugin works.</summary>
sealed class IntroStore(string connectionString)
{
    async Task<SqliteConnection> ConnectAsync()
    {
        var c = new SqliteConnection(connectionString);
        await c.OpenAsync();
        await using var x = c.CreateCommand();
        x.CommandText = string.Concat(new[] { Table(false), Table(true) }.Select(t => $"CREATE TABLE IF NOT EXISTS {t}(media_id INTEGER NOT NULL,plugin TEXT NOT NULL,size_bytes INTEGER NOT NULL,start_ticks INTEGER NOT NULL,end_ticks INTEGER NOT NULL,PRIMARY KEY(media_id,plugin));"));
        await x.ExecuteNonQueryAsync();
        return c;
    }

    static string Table(bool credits) => credits ? "media_credits" : "media_intros";

    public async Task SetAsync(string plugin, long mediaId, long size, TimeSpan? start, TimeSpan? end, bool credits = false)
    {
        await using var c = await ConnectAsync();
        await using var x = c.CreateCommand();
        x.CommandText = start is null || end is null ? $"DELETE FROM {Table(credits)} WHERE media_id=$i AND plugin=$p" : $"INSERT OR REPLACE INTO {Table(credits)}(media_id,plugin,size_bytes,start_ticks,end_ticks)VALUES($i,$p,$z,$s,$e)";
        foreach (var (name, value) in new (string, object)[] { ("$i", mediaId), ("$p", plugin), ("$z", size), ("$s", start?.Ticks ?? 0), ("$e", end?.Ticks ?? 0) }) x.Parameters.AddWithValue(name, value);
        await x.ExecuteNonQueryAsync();
    }

    /// <summary>A replaced file has another size, so the old times are not used for it.</summary>
    public async Task<List<(string Plugin, long Start, long End)>> GetAsync(long mediaId, long size, bool credits = false)
    {
        await using var c = await ConnectAsync();
        await using var x = c.CreateCommand();
        x.CommandText = $"SELECT plugin,start_ticks,end_ticks FROM {Table(credits)} WHERE media_id=$i AND size_bytes=$z";
        x.Parameters.AddWithValue("$i", mediaId); x.Parameters.AddWithValue("$z", size);
        await using var r = await x.ExecuteReaderAsync();
        var list = new List<(string, long, long)>();
        while (await r.ReadAsync()) list.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }
}

/// <summary>Reads the sound of a file for plugins: one file at a time in the whole server, slowly and with low priority, because the films may lie on another computer.</summary>
static class PluginAudio
{
    /// <summary>Times faster than playing.</summary>
    const int Speed = 20;
    static readonly SemaphoreSlim One = new(1, 1);

    public static async Task<short[]> ReadAsync(string path, TimeSpan from, TimeSpan length, int rate, CancellationToken stop)
    {
        if (rate is < 4000 or > 48000 || from < TimeSpan.Zero || length <= TimeSpan.Zero || length > TimeSpan.FromMinutes(30)) throw new ArgumentException("Dozwolone jest od 4000 do 48000 próbek na sekundę i najwyżej 30 minut dźwięku.");
        await One.WaitAsync(stop);
        try
        {
            await Watching.QuietAsync(stop);
            if (!File.Exists(path)) throw new FileNotFoundException("Plik jest teraz niedostępny.", path);
            var start = new ProcessStartInfo { FileName = Environment.GetEnvironmentVariable("KINORA_FFMPEG_PATH") ?? "ffmpeg", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            foreach (var a in (string[])["-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1", "-ss", Seconds(from), "-t", Seconds(length), "-i", path,
                "-map", "0:a:0", "-vn", "-sn", "-dn", "-ac", "1", "-ar", rate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1"]) start.ArgumentList.Add(a);
            using var process = Process.Start(start) ?? throw new PluginException("Nie udało się uruchomić FFmpeg.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already finished */ }
                var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
                using var sound = new MemoryStream();
                // FFmpeg stops when nobody takes its output, so taking it slowly also slows down the reading of the file. Its own -readrate is several times slower than asked.
                var (block, clock) = (new byte[rate * 2], Stopwatch.StartNew());
                for (int n; (n = await process.StandardOutput.BaseStream.ReadAsync(block, limit.Token)) > 0;)
                {
                    sound.Write(block, 0, n);
                    var early = TimeSpan.FromSeconds(sound.Length / 2.0 / rate / Speed) - clock.Elapsed;
                    if (early > TimeSpan.FromMilliseconds(20)) await Task.Delay(early, limit.Token);
                }
                await process.WaitForExitAsync(limit.Token);
                if (process.ExitCode != 0) throw new PluginException("FFmpeg nie odczytał dźwięku: " + (await errors).Trim());
                return MemoryMarshal.Cast<byte, short>(sound.GetBuffer().AsSpan(0, (int)sound.Length & ~1)).ToArray();
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new PluginException("Czytanie dźwięku trwało zbyt długo."); }
            finally { try { if (!process.HasExited) process.Kill(true); } catch { /* already finished */ } }
        }
        finally { One.Release(); }
    }
}
