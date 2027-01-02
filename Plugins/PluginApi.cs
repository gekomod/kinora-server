// Everything a plugin may rely on. Keep it stable: plugins of other people are built against it.
namespace Kinora.Plugins;

/// <summary>Describes the plugin. The panel reads it without running the plugin.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PluginAttribute(string name, string version) : Attribute
{
    public string Name { get; } = name;
    public string Version { get; } = version;
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>Choice: a list filled by ChoicesAsync. Empty stands for the first item of the list.</summary>
public enum SettingKind { Text, Secret, Number, Switch, Choice }

/// <summary>One field of the settings form in the panel. A switch holds "true" or "false".</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class SettingAttribute(string key, string label) : Attribute
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Help { get; set; } = "";
    public string Default { get; set; } = "";
    public SettingKind Kind { get; set; } = SettingKind.Text;
}

/// <summary>Type is "movie" or "episode". For an episode Title is the name of the episode.</summary>
public sealed record MediaItem(long Id, string Type, string Title, string? SeriesTitle, int? Season, int? Episode, int? Year, string? Overview, string? Poster,
    string[] Genres, double? Rating, int? TmdbId, string? ImdbId, string Library, string Path, long SizeBytes, TimeSpan? Duration, DateTime Added);

public sealed record Playback(string User, string Device, MediaItem Media, TimeSpan Position, bool Completed);

/// <summary>When: the last time it was watched. Without it the title is marked as watched, but does not appear in the history.</summary>
public sealed record WatchedItem(long MediaId, bool Completed, TimeSpan Position, DateTime? When);

/// <summary>PasswordPending: the account was added by a plugin and nobody has signed in yet.</summary>
public sealed record UserInfo(string Login, string Name, bool IsAdmin, bool Enabled, bool PasswordPending, DateTime? LastLogin);

/// <summary>Action is empty when the page opens, otherwise the data-action of the clicked button. Values holds the named fields of the form around it.</summary>
public sealed record PageRequest(string Action, IReadOnlyDictionary<string, string> Values)
{
    public string this[string field] => Values.GetValueOrDefault(field, "");
}

/// <summary>Somebody asked in the app for a title that is not in the library. Type is "movie" or "series".</summary>
public sealed record TitleRequest(string User, string Type, string Title, int? Year, string? Overview, string? Poster, int TmdbId);

public sealed record ServerError(string Category, string Title, string? Detail);

/// <summary>What the server offers to a plugin.</summary>
public interface IKinora
{
    string ServerName { get; }
    string ServerVersion { get; }
    /// <summary>A folder of its own; it stays after an update of the plugin.</summary>
    string DataFolder { get; }
    HttpClient Http { get; }
    string Setting(string key);
    bool IsOn(string key);
    Task<IReadOnlyList<MediaItem>> GetMediaAsync();
    /// <summary>Ids of films and episodes watched to the end: by the account with this login, or by anyone.</summary>
    Task<IReadOnlySet<long>> GetWatchedAsync(string? user = null);
    /// <summary>Asks TMDB with the key and language of the server, for example "tv/1399/season/1". Null when TMDB has no such page.</summary>
    Task<System.Text.Json.JsonElement?> TmdbAsync(string path, CancellationToken stop = default);
    Task<IReadOnlyList<UserInfo>> GetUsersAsync();
    /// <summary>Adds an ordinary account without a password: CheckPasswordAsync of this plugin decides about the first sign-in. False when the login is taken.
    /// Libraries: names of the only ones the account may see; null for all.</summary>
    Task<bool> AddUserAsync(string login, string name, IReadOnlyCollection<string>? libraries = null);
    /// <summary>Marks titles as watched or started by this account and adds them to the history. Newer entries in Kinora stay. Returns how many titles changed.</summary>
    Task<int> AddWatchedAsync(string login, IEnumerable<WatchedItem> watched, string source);
    /// <summary>Whether a film is playing now. Heavy work on the disks should wait.</summary>
    Task<bool> IsAnyoneWatchingAsync();
    /// <summary>Sound of the first track, one channel. The server reads one file at a time, slowly and with low priority: ten minutes of sound take about half a minute.</summary>
    Task<short[]> ReadAudioAsync(long mediaId, TimeSpan from, TimeSpan length, int samplesPerSecond, CancellationToken stop = default);
    /// <summary>The apps offer to skip this part of the episode while the plugin works. Null removes it.</summary>
    Task SetIntroAsync(long mediaId, TimeSpan? start, TimeSpan? end);
    /// <summary>Closing credits of the episode: the apps offer the next episode when they begin. Works like SetIntroAsync.</summary>
    Task SetCreditsAsync(long mediaId, TimeSpan? start, TimeSpan? end);
    /// <summary>Asks another plugin by its id, for example "sonarr". Null when it is not installed or does not work now. What to ask is up to that plugin. Waits two minutes at most.</summary>
    Task<string?> AskPluginAsync(string plugin, string question, CancellationToken stop = default);
    /// <summary>Writes to the log in the panel.</summary>
    Task LogAsync(string title, string? detail = null, bool warning = false);
}

/// <summary>Base class of a plugin. Calls come one at a time; an exception goes to the log and the plugin keeps working.</summary>
public abstract class KinoraPlugin
{
    public IKinora Kinora { get; internal set; } = null!;
    /// <summary>How often OnTimerAsync runs, at least every 10 seconds. Null: never.</summary>
    public virtual TimeSpan? Every => null;
    public virtual Task StartAsync(CancellationToken stop) => Task.CompletedTask;
    /// <summary>Has 5 seconds. Work left running outlives the plugin until the server restarts.</summary>
    public virtual Task StopAsync() => Task.CompletedTask;
    public virtual Task OnMediaAddedAsync(IReadOnlyList<MediaItem> added, CancellationToken stop) => Task.CompletedTask;
    public virtual Task OnPlaybackStartedAsync(Playback playback, CancellationToken stop) => Task.CompletedTask;
    public virtual Task OnPlaybackStoppedAsync(Playback playback, CancellationToken stop) => Task.CompletedTask;
    public virtual Task OnErrorAsync(ServerError error, CancellationToken stop) => Task.CompletedTask;
    public virtual Task OnTitleRequestedAsync(TitleRequest request, CancellationToken stop) => Task.CompletedTask;
    /// <summary>The administrator clicked "Dodam" or "Odrzuć". Called once for a title: User holds the names of everybody who asked for it.</summary>
    public virtual Task OnTitleDecidedAsync(TitleRequest request, bool accepted, CancellationToken stop) => Task.CompletedTask;
    /// <summary>Asked only about accounts this plugin added, until the first right password: the server then keeps it. Has 15 seconds and may run at the same time as other calls.</summary>
    public virtual Task<bool> CheckPasswordAsync(string login, string password, CancellationToken stop) => Task.FromResult(false);
    /// <summary>Optional: a page of the plugin in the panel. Returns HTML and is asked again after every click on a button with data-action.
    /// Encode titles, names and other foreign text with WebUtility.HtmlEncode. Has 30 seconds and may run at the same time as other calls.</summary>
    public virtual Task<string> PageAsync(PageRequest request, CancellationToken stop) => Task.FromResult("");
    /// <summary>Another plugin asks through AskPluginAsync. The text of an exception goes back to it. May run at the same time as other calls.</summary>
    public virtual Task<string> OnAskedAsync(string question, CancellationToken stop) => Task.FromResult("");
    /// <summary>The list for a setting of the kind Choice. Asked while the settings are open, on a separate copy of the plugin: StartAsync has not run,
    /// and Kinora.Setting returns what is typed in the form, even if not saved yet. The panel shows the text of an exception. All lists together have 25 seconds.</summary>
    public virtual Task<IReadOnlyList<string>> ChoicesAsync(string key, CancellationToken stop) => Task.FromResult<IReadOnlyList<string>>([]);
    public virtual Task OnTimerAsync(CancellationToken stop) => Task.CompletedTask;
}
