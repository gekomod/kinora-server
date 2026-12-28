// Przykładowy plugin Kinory: powiadomienia na kanale Discord.
// Opis wszystkich możliwości: README-PLUGINS.md w repozytorium kinora-server.

[Plugin("Powiadomienia Discord", "1.1", Author = "gekomod", Description = "Pisze na kanale Discord o nowych filmach, prośbach, oglądaniu i błędach serwera.")]
[Setting("webhook", "Adres webhooka", Kind = SettingKind.Secret, Help = "Discord: ustawienia kanału → Integracje → Webhooki → Kopiuj adres URL.")]
[Setting("added", "Nowe filmy i odcinki", Kind = SettingKind.Switch, Default = "true")]
[Setting("requests", "Ktoś prosi o film", Kind = SettingKind.Switch, Default = "true")]
[Setting("playing", "Ktoś zaczął oglądać", Kind = SettingKind.Switch, Default = "false")]
[Setting("errors", "Błędy serwera", Kind = SettingKind.Switch, Default = "true")]
public class DiscordPlugin : KinoraPlugin
{
    public override Task StartAsync(CancellationToken stop)
    {
        var address = Kinora.Setting("webhook");
        if (address != "" && !address.StartsWith("https://")) throw new Exception("Adres webhooka musi zaczynać się od https://.");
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
        var address = Kinora.Setting("webhook");
        if (address == "") return;
        var picture = poster?.StartsWith("https://") == true ? new { url = poster } : null;
        var message = new { username = Cut(Kinora.ServerName, 80), embeds = new[] { new { title = Cut(title, 250), description = Cut(text, 1500), thumbnail = picture } } };
        using var answer = await Kinora.Http.PostAsJsonAsync(address, message, stop);
        if (!answer.IsSuccessStatusCode) throw new Exception($"Discord odpowiedział błędem {(int)answer.StatusCode}. Sprawdź adres webhooka.");
    }
}
