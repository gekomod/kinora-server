using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KINORA.Server;

public sealed record MediaProbeResult(string? Title, int? Year, string? AudioLanguages, string? SubtitleLanguages, string? ReleaseFlags);

/// <summary>Reads embedded media tags via ffprobe. Missing ffprobe or malformed files are non-fatal.</summary>
public static class MediaProbe
{
    public static async Task<MediaProbeResult> ReadAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("KINORA_FFPROBE_PATH") ?? "ffprobe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-v"); start.ArgumentList.Add("error");
            start.ArgumentList.Add("-show_entries");
            start.ArgumentList.Add("format_tags=title,date,year,creation_time,description,comment:stream=codec_type:stream_tags=title,language,handler_name,date,year");
            start.ArgumentList.Add("-of"); start.ArgumentList.Add("json");
            start.ArgumentList.Add(path);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) return Empty();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask;
            _ = await errorTask;
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return Empty();
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("format", out var format) && format.TryGetProperty("tags", out var formatTags)) AddTags(formatTags, tags);
            var audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var subtitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = GetString(stream, "codec_type");
                    if (!stream.TryGetProperty("tags", out var streamTags)) continue;
                    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    AddTags(streamTags, values);
                    var language = values.GetValueOrDefault("language");
                    if (!string.IsNullOrWhiteSpace(language) && language is not "und" and not "unknown")
                    {
                        if (type == "audio") audio.Add(language);
                        if (type == "subtitle") subtitles.Add(language);
                    }
                }
            }
            var title = First(tags, "title", " TITL", "name");
            var year = ParseYear(First(tags, "date", "year", "creation_time", "date_released"));
            return new MediaProbeResult(CleanTag(title), year,
                audio.Count == 0 ? null : string.Join(", ", audio.OrderBy(x => x)),
                subtitles.Count == 0 ? null : string.Join(", ", subtitles.OrderBy(x => x)), null);
        }
        catch { return Empty(); }
    }

    public static string? GetReleaseFlags(string filename)
    {
        var flags = new[] { "MULTI", "DUAL AUDIO", "REMASTERED", "REMASTER", "DIRECTORS CUT", "DIRECTOR'S CUT", "EXTENDED", "THEATRICAL", "UNRATED", "IMAX", "PROPER", "REPACK", "HDR10+", "HDR10", "HDR", "DOLBY VISION", "DV" }
            .Where(flag => Regex.IsMatch(filename, $@"(?i)(?<![A-Z0-9]){Regex.Escape(flag).Replace("\\ ", "[ ._-]+")}(?![A-Z0-9])"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return flags.Length == 0 ? null : string.Join(", ", flags);
    }

    private static void AddTags(JsonElement element, Dictionary<string, string> target)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String)
                target[property.Name] = property.Value.GetString() ?? "";
    }
    private static string? GetString(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string? First(Dictionary<string, string> tags, params string[] keys)
    { foreach (var key in keys) if (tags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) return value; return null; }
    private static int? ParseYear(string? value)
    { if (string.IsNullOrWhiteSpace(value)) return null; var m = Regex.Match(value, @"(?<!\d)(19\d{2}|20\d{2})(?!\d)"); return m.Success && int.TryParse(m.Value, out var y) ? y : null; }
    private static string? CleanTag(string? value)
    { if (string.IsNullOrWhiteSpace(value)) return null; var s = Regex.Replace(value.Trim(), @"\s+", " "); return s.Length > 180 ? s[..180] : s; }
    private static MediaProbeResult Empty() => new(null, null, null, null, null);
}
