using System.Text.Json;

/// <summary>Picks the title logo from a TMDB "images" answer.</summary>
static class TitleLogo
{
    /// <summary>The metadata language first, then English, then a logo without words. Empty when there is none the apps can show.</summary>
    public static string Pick(JsonElement images, string language)
    {
        if (!images.TryGetProperty("logos", out var logos) || logos.ValueKind != JsonValueKind.Array) return "";
        var wanted = language.Split('-')[0].ToLowerInvariant();
        static string? Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Rank(JsonElement e) => Text(e, "iso_639_1") is { Length: > 0 } l ? l == wanted ? 0 : l == "en" ? 1 : 3 : 2;
        // TVs cannot show SVG reliably, so only PNG counts.
        return logos.EnumerateArray().Where(e => Rank(e) < 3 && Text(e, "file_path")?.EndsWith(".png", StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(Rank).ThenByDescending(e => e.TryGetProperty("vote_average", out var v) && v.TryGetDouble(out var d) ? d : 0)
            .Select(e => "https://image.tmdb.org/t/p/w500" + Text(e, "file_path")).FirstOrDefault() ?? "";
    }
}
