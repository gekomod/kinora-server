// Plugin Kinory: powiadomienia w Telegramie.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.
using System.Text.Json;
using System.Text.RegularExpressions;

[Plugin("Powiadomienia Telegram", "1.1", Author = "gekomod", Description = "Pisze w Telegramie o nowych filmach, prośbach, oglądaniu i błędach serwera.")]
[Setting("token", "Token bota", Kind = SettingKind.Secret, Help = "Telegram: napisz do @BotFather, wyślij /newbot i skopiuj token.")]
[Setting("chat", "ID czatu", Help = "Najpierw napisz coś do swojego bota. Swój numer poda Ci np. @userinfobot. Dla kanału wpisz @nazwa i dodaj bota jako administratora.")]
[Setting("added", "Nowe filmy i odcinki", Kind = SettingKind.Switch, Default = "true")]
[Setting("requests", "Ktoś prosi o film", Kind = SettingKind.Switch, Default = "true")]
[Setting("playing", "Ktoś zaczął oglądać", Kind = SettingKind.Switch, Default = "false")]
[Setting("errors", "Błędy serwera", Kind = SettingKind.Switch, Default = "true")]
public class TelegramPlugin : KinoraPlugin
{
    const string Server = "https://api.telegram.org";

    public override Task StartAsync(CancellationToken stop)
    {
        var token = Kinora.Setting("token").Trim();
        if (token != "" && !Regex.IsMatch(token, @"^\d+:[\w-]+$")) throw new Exception("Token bota ma postać 123456:ABC-DEF. Skopiuj go w całości od @BotFather.");
        return Task.CompletedTask;
    }

    public override Task OnMediaAddedAsync(IReadOnlyList<MediaItem> added, CancellationToken stop)
    {
        if (!Kinora.IsOn("added")) return Task.CompletedTask;
        if (added.Count == 1) return SendAsync("Nowość: " + Name(added[0]), added[0].Overview, added[0].Poster, stop);
        var list = string.Join("\n", added.Take(15).Select(m => "• " + Name(m)));
        return SendAsync($"Nowości w bibliotece: {added.Count}", added.Count > 15 ? list + $"\n… i jeszcze {added.Count - 15}" : list, null, stop);
    }

    public override Task OnPlaybackStartedAsync(Playback p, CancellationToken stop) =>
        Kinora.IsOn("playing") ? SendAsync($"{p.User} ogląda: {Name(p.Media)}", p.Device, p.Media.Poster, stop) : Task.CompletedTask;

    public override Task OnTitleRequestedAsync(TitleRequest r, CancellationToken stop) =>
        Kinora.IsOn("requests") ? SendAsync($"{r.User} prosi o {(r.Type == "series" ? "serial" : "film")}: {r.Title}{(r.Year is { } year ? $" ({year})" : "")}", r.Overview, r.Poster, stop) : Task.CompletedTask;

    public override Task OnErrorAsync(ServerError e, CancellationToken stop) =>
        Kinora.IsOn("errors") ? SendAsync("Błąd: " + e.Title, e.Detail, null, stop) : Task.CompletedTask;

    static string Name(MediaItem m) => m.Type == "episode" ? $"{m.SeriesTitle} S{m.Season:00}E{m.Episode:00} – {m.Title}" : m.Year is { } year ? $"{m.Title} ({year})" : m.Title;
    static string Cut(string? text, int length) => text == null ? "" : text.Length <= length ? text : text[..(length - 1)] + "…";

    async Task SendAsync(string title, string? text, string? poster, CancellationToken stop)
    {
        var (token, chat) = (Kinora.Setting("token").Trim(), Kinora.Setting("chat").Trim());
        if (token == "" || chat == "") return;
        // Telegram allows 1024 characters under a picture and 4096 without one.
        var message = $"{Cut(title, 250)}\n{Cut(text, 700)}".Trim();
        if (poster?.StartsWith("https://") == true && await CallAsync(token, "sendPhoto", new { chat_id = chat, photo = poster, caption = message }, stop) == null) return;
        message = $"{Cut(title, 250)}\n{Cut(text, 3500)}".Trim();
        if (await CallAsync(token, "sendMessage", new { chat_id = chat, text = message, link_preview_options = new { is_disabled = true } }, stop) is { } error)
            throw new Exception($"Telegram nie przyjął wiadomości: {error}. Sprawdź token i ID czatu.");
    }

    /// <summary>Null when it worked, otherwise what Telegram said.</summary>
    async Task<string?> CallAsync(string token, string method, object body, CancellationToken stop)
    {
        using var answer = await Kinora.Http.PostAsJsonAsync($"{Server}/bot{token}/{method}", body, stop);
        if (answer.IsSuccessStatusCode) return null;
        try { return (await answer.Content.ReadFromJsonAsync<JsonElement>(stop)).GetProperty("description").GetString() ?? $"błąd {(int)answer.StatusCode}"; }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return $"błąd {(int)answer.StatusCode}"; }
    }
}
