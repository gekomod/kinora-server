using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Kinora.Plugins;

namespace KINORA.Server;

/// <summary>Kept in the database, so it is part of the backup.</summary>
sealed record PluginChoice(bool Enabled, Dictionary<string, string> Settings);
/// <summary>Kept next to the plugin. Stamp tells whether the files are still the ones that were built.</summary>
sealed record PluginState(string Origin, string Stamp, PluginInfo? Info);

/// <summary>
/// Plugins live in folders under "plugins" in the data folder. They run inside the server with all its rights, so a new one stays off
/// until the administrator turns it on.
/// </summary>
sealed partial class PluginHost(string dataDir, Database db, JellyfinCatalog catalog, IdentityActivityStore identity, EventLogStore events, ScanCoordinator scans, TitleRequests requests, IntroStore intros, IHttpClientFactory clients, IServiceProvider services, ILogger<PluginHost> logger) : BackgroundService
{
    public const int MaxBytes = 50_000_000;
    const int MaxFiles = 3000;
    const string StateFile = ".kinora.json", Marker = ".starting", Launching = "start", Suspicion = ".crashed", LocalOrigin = "plik";
    static readonly TimeSpan Trial = TimeSpan.FromSeconds(30);

    sealed class Running(string id, PluginInfo info, KinoraPlugin plugin, PluginContext context, CancellationTokenSource stop)
    {
        public string Id => id;
        public PluginInfo Info => info;
        public KinoraPlugin Plugin => plugin;
        public PluginContext Context => context;
        public CancellationTokenSource Stop => stop;
        public Channel<Func<CancellationToken, Task>> Work { get; } = Channel.CreateBounded<Func<CancellationToken, Task>>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        /// <summary>A plugin has a page when it writes one.</summary>
        public bool HasPage { get; } = plugin.GetType().GetMethod(nameof(KinoraPlugin.PageAsync), [typeof(PageRequest), typeof(CancellationToken)])?.DeclaringType != typeof(KinoraPlugin);
        public Task Loop = Task.CompletedTask;
        public Timer? Timer;
        public int TimerWaiting;
        public (string Text, DateTime Time) LastError;
    }

    readonly string _root = Path.Combine(dataDir, "plugins");
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ConcurrentDictionary<string, Running> _running = new();
    readonly ConcurrentDictionary<string, string> _errors = new();
    readonly SemaphoreSlim _mediaGate = new(1, 1);
    HashSet<string>? _known;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,59}$")] private static partial Regex IdRule();
    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9-]+)/([A-Za-z0-9._-]+?)(?:\.git)?(?:/tree/([^/?#]+)((?:/[^/?#]+)*))?/?$")] private static partial Regex GitHubRule();

    // --- choices and state ---
    async Task<PluginChoice> ChoiceAsync(string id)
    {
        try { return JsonSerializer.Deserialize<PluginChoice>(await db.GetSettingAsync("plugin:" + id) is { Length: > 0 } json ? json : "{}") is { Settings: not null } c ? c : new(false, []); }
        catch (JsonException) { return new(false, []); }
    }
    Task SaveChoiceAsync(string id, PluginChoice choice) => db.SetSettingAsync("plugin:" + id, JsonSerializer.Serialize(choice));

    static int _builds;
    /// <summary>The compiler needs a few hundred megabytes for a moment. Given back once no plugin has been built for a while.</summary>
    static async Task<PluginInfo> BuildAsync(string folder, CancellationToken cancel)
    {
        try { return await Task.Run(() => PluginBuilder.Prepare(folder, cancel), cancel); }
        finally
        {
            var mine = Interlocked.Increment(ref _builds);
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => { if (mine == Volatile.Read(ref _builds)) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true); }, TaskScheduler.Default);
        }
    }

    static PluginState? State(string folder)
    {
        try { return JsonSerializer.Deserialize<PluginState>(File.ReadAllText(Path.Combine(folder, StateFile))); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    static void SaveState(string folder, PluginState state) => File.WriteAllText(Path.Combine(folder, StateFile), JsonSerializer.Serialize(state));

    /// <summary>Changes with the files and with the version of the server, which may have changed what plugins are built against.</summary>
    static string Stamp(string folder)
    {
        var text = new StringBuilder(AppInfo.Version);
        foreach (var f in PluginBuilder.Sources(folder).Concat(PluginBuilder.Libraries(folder)).Select(f => new FileInfo(f))) text.Append('|').Append(Path.GetRelativePath(folder, f.FullName)).Append(f.Length).Append(':').Append(f.LastWriteTimeUtc.Ticks);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    string? Folder(string id) => IdRule().IsMatch(id) && Directory.Exists(Path.Combine(_root, id)) ? Path.Combine(_root, id) : null;
    string Existing(string id) => Folder(id) ?? throw new PluginException("Nie ma takiego pluginu.");

    public async Task<object> ListAsync()
    {
        Directory.CreateDirectory(_root);
        var list = new List<object>();
        foreach (var folder in Directory.GetDirectories(_root).Where(d => IdRule().IsMatch(Path.GetFileName(d))).Order(StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileName(folder);
            var (state, choice) = (State(folder), await ChoiceAsync(id));
            var info = _running.TryGetValue(id, out var run) ? run.Info : state?.Info;
            list.Add(new
            {
                id, name = info?.Name ?? id, version = info?.Version, author = info?.Author, description = info?.Description, enabled = choice.Enabled, running = run != null, page = run?.HasPage == true, error = _errors.GetValueOrDefault(id),
                source = state?.Origin is { } o && o.StartsWith("https://") ? o : null, isNew = info == null,
                settings = info?.Settings.Select(s => new { s.Key, s.Label, s.Help, s.Kind, value = s.Kind == "secret" ? "" : choice.Settings.GetValueOrDefault(s.Key, s.Default), saved = s.Kind == "secret" && choice.Settings.GetValueOrDefault(s.Key, "") != "" })
            });
        }
        return new { folder = _root, items = list, examples = Examples().Select(x => x.Info) };
    }

    // --- plugins that come with the server ---
    static IEnumerable<(string Id, object Info, string Resource)> Examples() => Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith("plugin/")).Select(n => (Id: n[7..^3], n))
        .Select(x => (x.Id, (object)(x.Id switch { "discord" => new { id = x.Id, name = "Powiadomienia Discord", description = "Pisze na kanale Discord o nowych filmach, oglądaniu i błędach serwera." },
            "telegram" => new { id = x.Id, name = "Powiadomienia Telegram", description = "Pisze w Telegramie o nowych filmach, oglądaniu i błędach serwera." },
            "miejsce" => new { id = x.Id, name = "Mało miejsca na dysku", description = "Ostrzega w Dzienniku, gdy na dysku z filmami lub danymi serwera zostaje mało miejsca." },
            "tydzien" => new { id = x.Id, name = "Podsumowanie tygodnia", description = "Raz w tygodniu pisze na Discord lub Telegram, co doszło i co oglądano." },
            "odcinki" => new { id = x.Id, name = "Brakujące odcinki", description = "Raz dziennie porównuje seriale z TMDB i pokazuje, których odcinków brakuje. Z pluginem „Sonarr” od razu je pobierzesz." },
            "obejrzec" => new { id = x.Id, name = "Co obejrzeć", description = "Raz w tygodniu proponuje kilka nieobejrzanych filmów z biblioteki." },
            "czolowki" => new { id = x.Id, name = "Pomiń czołówkę", description = "Znajduje czołówki i napisy końcowe seriali po powtarzającej się muzyce. Aplikacje pokazują wtedy przycisk „Pomiń czołówkę” i kartę następnego odcinka." },
            "radarr" => new { id = x.Id, name = "Radarr", description = "Po kliknięciu „Dodam” przy prośbie wysyła film do Radarra, który go szuka i pobiera." },
            "sonarr" => new { id = x.Id, name = "Sonarr", description = "Po kliknięciu „Dodam” przy prośbie wysyła serial do Sonarra, który szuka wszystkich odcinków i je pobiera." },
            "jellyfin" => new { id = x.Id, name = "Import użytkowników z Jellyfin", description = "Przenosi konta i historię oglądania. Stare hasła działają dalej." },
            _ => new { id = x.Id, name = x.Id, description = "" } }), x.n));

    public Task<object> InstallExampleAsync(string id, CancellationToken cancel)
    {
        var resource = Examples().FirstOrDefault(x => x.Id == id).Resource ?? throw new PluginException("Nie ma takiego pluginu.");
        return InstallAsync("kinora:" + id, async stage =>
        {
            await using var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!;
            await using var to = File.Create(Path.Combine(stage, "Plugin.cs"));
            await from.CopyToAsync(to, cancel);
        }, cancel);
    }

    /// <summary>A plugin that comes with the server is updated together with it.</summary>
    static async Task RefreshExampleAsync(string folder, PluginState? state)
    {
        if (state?.Origin.StartsWith("kinora:") != true || Examples().FirstOrDefault(x => x.Id == state.Origin[7..]).Resource is not { } resource) return;
        using var fresh = new MemoryStream();
        await using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!) await from.CopyToAsync(fresh);
        var file = Path.Combine(folder, "Plugin.cs");
        if (!File.Exists(file) || !(await File.ReadAllBytesAsync(file)).AsSpan().SequenceEqual(fresh.ToArray())) await File.WriteAllBytesAsync(file, fresh.ToArray());
    }

    // --- installation ---
    public Task<object> InstallFileAsync(string fileName, byte[] content, CancellationToken cancel) => InstallAsync(LocalOrigin, async stage =>
    {
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".zip": Unpack(content, stage, null, strip: false); break;
            case ".cs": await File.WriteAllBytesAsync(Path.Combine(stage, "Plugin.cs"), content, cancel); break;
            case ".dll": await File.WriteAllBytesAsync(Path.Combine(stage, "Plugin.dll"), content, cancel); break;
            default: throw new PluginException("Wybierz plik .cs, .dll lub .zip.");
        }
    }, cancel);

    public Task<object> InstallGitHubAsync(string? address, CancellationToken cancel)
    {
        address = (address ?? "").Trim();
        var m = GitHubRule().Match(address);
        if (!m.Success) throw new PluginException("Wklej adres w postaci https://github.com/autor/plugin.");
        return InstallAsync(address.TrimEnd('/'), async stage =>
        {
            using var client = clients.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(2);
            using var response = await client.GetAsync($"https://github.com/{m.Groups[1].Value}/{m.Groups[2].Value}/archive/{(m.Groups[3].Success ? m.Groups[3].Value : "HEAD")}.zip", HttpCompletionOption.ResponseHeadersRead, cancel);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new PluginException("GitHub nie zna tego adresu albo repozytorium jest prywatne.");
            if (!response.IsSuccessStatusCode) throw new PluginException($"GitHub odpowiedział błędem {(int)response.StatusCode}. Spróbuj później.");
            await using var body = await response.Content.ReadAsStreamAsync(cancel);
            Unpack(await ReadAsync(body, cancel), stage, Uri.UnescapeDataString(m.Groups[4].Value).Trim('/'), strip: true);
        }, cancel);
    }

    public static async Task<byte[]> ReadAsync(Stream from, CancellationToken cancel)
    {
        using var all = new MemoryStream();
        var buffer = new byte[81920];
        for (int n; (n = await from.ReadAsync(buffer, cancel)) > 0;)
        {
            if (all.Length + n > MaxBytes) throw new PluginException("Plik jest za duży. Limit to 50 MB.");
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }

    /// <summary>Strip: GitHub packs everything into one folder. Only: takes just that folder of the repository.</summary>
    static void Unpack(byte[] content, string stage, string? only, bool strip)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content));
            var files = zip.Entries.Where(e => e.Name.Length > 0).Select(e => (Entry: e, Path: e.FullName.Replace('\\', '/'))).ToList();
            strip |= files.Count > 0 && files.All(f => f.Path.Contains('/')) && files.Select(f => f.Path.Split('/')[0]).Distinct().Count() == 1;
            if (strip) files = files.Select(f => (f.Entry, Path: f.Path[(f.Path.IndexOf('/') + 1)..])).ToList();
            if (!string.IsNullOrEmpty(only)) files = files.Where(f => f.Path.StartsWith(only + "/", StringComparison.Ordinal)).Select(f => (f.Entry, Path: f.Path[(only.Length + 1)..])).ToList();
            // Names with a dot and the folder of the plugin's own data belong to the server.
            files = files.Where(f => f.Path.Split('/') is var parts && !parts.Any(p => p.StartsWith('.') && p != "..") && !parts[0].Equals("data", StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count > MaxFiles) throw new PluginException("Paczka ma za dużo plików.");
            long left = MaxBytes;
            var root = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
            foreach (var (entry, path) in files)
            {
                var target = Path.GetFullPath(Path.Combine(stage, path));
                if (!target.StartsWith(root, StringComparison.Ordinal)) throw new PluginException("Paczka ma nieprawidłowe ścieżki plików.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var from = entry.Open();
                using var to = File.Create(target);
                var buffer = new byte[81920];
                for (int n; (n = from.Read(buffer)) > 0;) { if ((left -= n) < 0) throw new PluginException("Paczka po rozpakowaniu jest za duża. Limit to 50 MB."); to.Write(buffer, 0, n); }
            }
        }
        catch (InvalidDataException) { throw new PluginException("To nie jest prawidłowy plik ZIP."); }
    }

    /// <summary>Everything is built aside first. When something is wrong, the plugin installed before stays as it was.</summary>
    async Task<object> InstallAsync(string origin, Func<string, Task> fill, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        var stage = Path.Combine(_root, ".new-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stage);
            await fill(stage);
            var info = await BuildAsync(stage, cancel);
            var id = Slug(info.Name);
            SaveState(stage, new(origin, Stamp(stage), info));
            var folder = Path.Combine(_root, id);
            var before = Directory.Exists(folder) ? State(folder) : null;
            var update = Directory.Exists(folder);
            var choice = await ChoiceAsync(id);
            // The same name from another place is somebody else's code: it needs a new consent.
            if (update && choice.Enabled && before?.Origin != origin) await SaveChoiceAsync(id, choice = choice with { Enabled = false });
            await StopPluginAsync(id);
            if (update)
            {
                var old = Path.Combine(_root, ".old-" + Guid.NewGuid().ToString("N"));
                Directory.Move(folder, old);
                try { Directory.Move(stage, folder); if (Directory.Exists(Path.Combine(old, "data"))) Directory.Move(Path.Combine(old, "data"), Path.Combine(folder, "data")); }
                catch { if (Directory.Exists(folder)) Directory.Delete(folder, true); Directory.Move(old, folder); if (choice.Enabled) await StartPluginAsync(id); throw; }
                Remove(old);
            }
            else Directory.Move(stage, folder);
            _errors.TryRemove(id, out _);
            await events.WriteAsync("information", "plugins", update ? "Zaktualizowano plugin" : "Dodano plugin", $"{info.Name} {info.Version}; źródło: {origin}");
            if (choice.Enabled) await StartPluginAsync(id);
            return new { id, name = info.Name, version = info.Version, updated = update, enabled = choice.Enabled, error = _errors.GetValueOrDefault(id) };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested) { throw new PluginException("Nie udało się pobrać pluginu z GitHuba. Sprawdź połączenie serwera z internetem."); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { throw new PluginException("Nie udało się zapisać pluginu: " + e.Message); }
        finally { Remove(stage); _gate.Release(); }
    }

    void Remove(string folder) { try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogWarning("Nie usunięto folderu {Folder}: {Error}", folder, e.Message); } }

    static string Slug(string name)
    {
        var plain = Regex.Replace(JellyfinCatalog.Fold(name).Replace('ł', 'l'), "[^a-z0-9]+", "-").Trim('-');
        return plain.Length == 0 ? "plugin-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8].ToLowerInvariant() : plain.Length > 60 ? plain[..60].TrimEnd('-') : plain;
    }

    public async Task<object> UpdateAsync(string id, CancellationToken cancel) => State(Existing(id))?.Origin switch
    {
        { } o when o.StartsWith("https://") => await InstallGitHubAsync(o, cancel),
        { } o when o.StartsWith("kinora:") => await InstallExampleAsync(o[7..], cancel),
        _ => throw new PluginException("Ten plugin dodano z pliku. Aby go zaktualizować, dodaj nowszy plik.")
    };

    // --- switching, settings, removal ---
    public async Task<string?> EnableAsync(string id, bool on)
    {
        await _gate.WaitAsync();
        try
        {
            Existing(id);
            await StopPluginAsync(id);
            _errors.TryRemove(id, out _);
            await SaveChoiceAsync(id, await ChoiceAsync(id) with { Enabled = on });
            if (on) await StartPluginAsync(id);
            await events.WriteAsync("information", "plugins", on ? "Włączono plugin" : "Wyłączono plugin", id);
            return _errors.GetValueOrDefault(id);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> ConfigureAsync(string id, Dictionary<string, string?> values)
    {
        await _gate.WaitAsync();
        try
        {
            var info = State(Existing(id))?.Info ?? throw new PluginException("Najpierw włącz plugin.");
            var choice = await ChoiceAsync(id);
            await SaveChoiceAsync(id, choice with { Settings = Merge(info, choice.Settings, values) });
            if (!choice.Enabled) return null;
            await StopPluginAsync(id);
            _errors.TryRemove(id, out _);
            await StartPluginAsync(id);
            return _errors.GetValueOrDefault(id);
        }
        finally { _gate.Release(); }
    }

    /// <summary>What the form holds on top of what is saved. An empty secret means the saved one.</summary>
    static Dictionary<string, string> Merge(PluginInfo info, Dictionary<string, string> saved, Dictionary<string, string?> values)
    {
        var settings = new Dictionary<string, string>(saved);
        foreach (var s in info.Settings)
            if (values.TryGetValue(s.Key, out var v) && v != null && !(s.Kind == "secret" && v == "")) settings[s.Key] = v.Length <= 4000 ? v.Trim() : throw new PluginException($"Za długa wartość: {s.Label}.");
        return settings;
    }

    /// <summary>Lists for the settings form. Only for a plugin that is turned on: before that none of its code may run. It may still be one that did not start, for example without an address.</summary>
    public async Task<object> ChoicesAsync(string id, Dictionary<string, string?> values, CancellationToken cancel)
    {
        PluginInfo info;
        PluginContext context;
        KinoraPlugin plugin;
        await _gate.WaitAsync(cancel);
        try
        {
            var (folder, choice) = (Existing(id), await ChoiceAsync(id));
            if (!choice.Enabled) throw new PluginException("Włącz plugin, aby wybierać z listy.");
            info = State(folder)?.Info is { } built && File.Exists(Path.Combine(folder, built.File)) ? built : throw new PluginException("Ten plugin nie jest zbudowany.");
            (context, plugin) = Create(folder, info, await ApiAsync(id, info, Merge(info, choice.Settings, values)));
        }
        catch (Exception e) when (e is not (PluginException or OperationCanceledException)) { throw new PluginException("Nie udało się utworzyć pluginu: " + (e.InnerException ?? e).Message); }
        finally { _gate.Release(); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var lists = new Dictionary<string, IReadOnlyList<string>>();
            foreach (var s in info.Settings.Where(s => s.Kind == "choice")) lists[s.Key] = await Task.Run(() => plugin.ChoicesAsync(s.Key, limit.Token)).WaitAsync(limit.Token);
            return new { lists };
        }
        catch (Exception e) { throw new PluginException(e is OperationCanceledException ? "Plugin nie podał list w ciągu 25 sekund." : e.Message); }
        finally { context.Unload(); }
    }

    public async Task DeleteAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            var folder = Existing(id);
            await StopPluginAsync(id);
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new PluginException("Nie udało się usunąć folderu pluginu: " + e.Message); }
            await db.SetSettingAsync("plugin:" + id, "");
            _errors.TryRemove(id, out _);
            await events.WriteAsync("information", "plugins", "Usunięto plugin", id);
        }
        finally { _gate.Release(); }
    }

    // --- running ---
    async Task<Api> ApiAsync(string id, PluginInfo info, Dictionary<string, string> settings) =>
        new(this, id, Path.Combine(_root, id, "data"), info, settings, await db.GetSettingAsync("server_name") ?? "KINORA Server", clients.CreateClient("plugins"));

    static (PluginContext Context, KinoraPlugin Plugin) Create(string folder, PluginInfo info, IKinora api)
    {
        var context = new PluginContext(folder);
        try
        {
            var plugin = (KinoraPlugin)(Activator.CreateInstance(context.LoadFile(Path.Combine(folder, info.File)).GetType(info.Type, true)!) ?? throw new PluginException("Nie udało się utworzyć pluginu."));
            plugin.Kinora = api;
            return (context, plugin);
        }
        catch { context.Unload(); throw; }
    }

    async Task StartPluginAsync(string id)
    {
        var folder = Path.Combine(_root, id);
        Running? run = null;
        var stopping = new CancellationTokenSource();
        try
        {
            var state = State(folder);
            await RefreshExampleAsync(folder, state);
            var stamp = Stamp(folder);
            if (state?.Info == null || state.Stamp != stamp || !File.Exists(Path.Combine(folder, state.Info.File)))
                SaveState(folder, state = new(state?.Origin ?? LocalOrigin, stamp, await BuildAsync(folder, default)));
            var info = state.Info!;
            Directory.CreateDirectory(Path.Combine(folder, "data"));
            // Stays for a while: when the server dies now, the next start leaves this plugin off.
            await File.WriteAllTextAsync(Path.Combine(folder, Marker), Launching);
            var api = await ApiAsync(id, info, (await ChoiceAsync(id)).Settings);
            run = await Task.Run(async () =>
            {
                var (context, plugin) = Create(folder, info, api);
                try
                {
                    await plugin.StartAsync(stopping.Token);
                    return new Running(id, info, plugin, context, stopping);
                }
                catch { context.Unload(); throw; }
            }).WaitAsync(TimeSpan.FromSeconds(30));
            _running[id] = run;
            run.Loop = Task.Run(() => LoopAsync(run));
            if (run.Plugin.Every is { } every)
            {
                every = every < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : every > TimeSpan.FromDays(30) ? TimeSpan.FromDays(30) : every;
                // A slow plugin gets one waiting call, not a queue of them.
                run.Timer = new Timer(_ => { if (Interlocked.Exchange(ref run.TimerWaiting, 1) == 0) run.Work.Writer.TryWrite(stop => { Volatile.Write(ref run.TimerWaiting, 0); return run.Plugin.OnTimerAsync(stop); }); }, null, every, every);
            }
            await File.WriteAllTextAsync(Path.Combine(folder, Marker), "");
            _ = Task.Delay(Trial, run.Stop.Token).ContinueWith(_ => { Unmark(id); File.Delete(Path.Combine(_root, Suspicion)); }, default, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        catch (Exception e)
        {
            stopping.Cancel();
            if (run != null) await StopPluginAsync(id);
            Unmark(id);
            e = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
            _errors[id] = e is PluginException ? e.Message : e is TimeoutException ? "Plugin nie uruchomił się w ciągu 30 sekund." : $"{e.GetType().Name}: {e.Message}";
            await events.WriteAsync("error", "plugins", "Plugin nie działa", $"{id}: {_errors[id]}");
        }
    }

    void Unmark(string id) { try { File.Delete(Path.Combine(_root, id, Marker)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* removed with its folder */ } }

    async Task LoopAsync(Running run)
    {
        try
        {
            await foreach (var work in run.Work.Reader.ReadAllAsync(run.Stop.Token))
                try { await work(run.Stop.Token); }
                catch (OperationCanceledException) when (run.Stop.IsCancellationRequested) { return; }
                catch (Exception e)
                {
                    var text = e is PluginException ? e.Message : $"{e.GetType().Name}: {e.Message}";
                    _errors[run.Id] = text;
                    if (run.LastError.Text == text && DateTime.UtcNow - run.LastError.Time < TimeSpan.FromMinutes(10)) continue;
                    run.LastError = (text, DateTime.UtcNow);
                    await events.WriteAsync("error", "plugins", "Błąd pluginu", $"{run.Info.Name}: {text}");
                }
        }
        catch (OperationCanceledException) { /* turned off */ }
    }

    async Task StopPluginAsync(string id)
    {
        if (!_running.TryRemove(id, out var run)) return;
        if (run.Timer != null) await run.Timer.DisposeAsync();
        run.Work.Writer.TryComplete();
        await run.Stop.CancelAsync();
        try { await Task.WhenAll(run.Loop, Task.Run(run.Plugin.StopAsync)).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) { logger.LogWarning("Plugin {Id} nie zatrzymał się poprawnie: {Error}", id, e.Message); }
        Unmark(id);
        run.Context.Unload();
    }

    void Tell(Func<KinoraPlugin, CancellationToken, Task> call) { foreach (var run in _running.Values) run.Work.Writer.TryWrite(stop => call(run.Plugin, stop)); }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();
        try
        {
            Directory.CreateDirectory(_root);
            foreach (var left in Directory.GetDirectories(_root, ".new-*")) Remove(left);
            events.Written += OnLog; requests.Asked += OnRequest; requests.Decided += OnDecision; identity.PlaybackChanged += OnPlayback; scans.Finished += OnScan; identity.CheckElsewhere = CheckPasswordAsync;
            _known = (await MediaAsync()).Select(x => x.Path).ToHashSet();
            await _gate.WaitAsync(stop);
            try
            {
                var all = Directory.GetDirectories(_root).Select(d => Path.GetFileName(d)!).Where(n => IdRule().IsMatch(n)).ToList();
                var marked = all.Where(id => File.Exists(Path.Combine(_root, id, Marker))).ToList();
                // The one that was just being started is the culprit. Without one, it may have been a power cut: all the recently started go off only after a second time in a row.
                var guilty = marked.Where(id => File.ReadAllText(Path.Combine(_root, id, Marker)) == Launching).ToList();
                var suspicion = Path.Combine(_root, Suspicion);
                if (guilty.Count == 0 && marked.Count > 0 && !File.Exists(suspicion)) File.WriteAllText(suspicion, "");
                else { if (guilty.Count == 0) guilty = marked; File.Delete(suspicion); }
                foreach (var id in marked) Unmark(id);
                foreach (var id in all)
                {
                    stop.ThrowIfCancellationRequested();
                    var choice = await ChoiceAsync(id);
                    if (!choice.Enabled) continue;
                    if (guilty.Contains(id))
                    {
                        await SaveChoiceAsync(id, choice with { Enabled = false });
                        _errors[id] = "Serwer przerwał pracę zaraz po uruchomieniu tego pluginu, dlatego plugin został wyłączony.";
                        await events.WriteAsync("warning", "plugins", "Wyłączono plugin po awarii serwera", id);
                    }
                    else await StartPluginAsync(id);
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(Timeout.Infinite, stop);
        }
        catch (OperationCanceledException) { /* the server stops */ }
        catch (Exception e) { logger.LogError(e, "Pluginy nie działają"); await events.WriteAsync("error", "server", "Pluginy nie działają", e.Message); }
        finally
        {
            events.Written -= OnLog; requests.Asked -= OnRequest; requests.Decided -= OnDecision; identity.PlaybackChanged -= OnPlayback; scans.Finished -= OnScan; identity.CheckElsewhere = null;
            await Task.WhenAll(_running.Keys.ToList().Select(StopPluginAsync));
        }
    }

    // --- what happens in the server ---
    void OnLog(string level, string category, string title, string? detail)
    {
        if (level == "error" && category != "plugins") Tell((p, stop) => p.OnErrorAsync(new(category, title, detail), stop));
    }

    void OnRequest(TitleRequest x) => Tell((p, stop) => p.OnTitleRequestedAsync(x, stop));
    void OnDecision(TitleRequest x, bool accepted) => Tell((p, stop) => p.OnTitleDecidedAsync(x, accepted, stop));

    void OnPlayback(PlaybackChange x) => Background(async () =>
    {
        if (_running.IsEmpty) return;
        var media = (await MediaAsync()).FirstOrDefault(m => m.Id == x.MediaId);
        if (media == null) return;
        var playback = new Playback(await identity.DisplayNameAsync(x.UserId) ?? "?", x.Device, media, TimeSpan.FromSeconds(x.Position), x.Completed);
        Tell((p, stop) => x.Started ? p.OnPlaybackStartedAsync(playback, stop) : p.OnPlaybackStoppedAsync(playback, stop));
    });

    void OnScan() => Background(async () =>
    {
        await _mediaGate.WaitAsync();
        try
        {
            catalog.Invalidate();
            var now = await MediaAsync();
            var added = _known == null ? [] : now.Where(m => !_known.Contains(m.Path)).ToList();
            _known = now.Select(m => m.Path).ToHashSet();
            if (added.Count > 0) Tell((p, stop) => p.OnMediaAddedAsync(added, stop));
        }
        finally { _mediaGate.Release(); }
    });

    void Background(Func<Task> work) => _ = Task.Run(async () => { try { await work(); } catch (Exception e) { logger.LogWarning(e, "Nie przekazano zdarzenia pluginom"); } });

    Task LogAsync(string level, string category, string title, string? detail) => events.WriteAsync(level, category, title, detail);

    async Task<bool> CheckPasswordAsync(string id, string login, string password)
    {
        if (!_running.TryGetValue(id, out var run))
        {
            await events.WriteAsync("warning", "plugins", "Nie sprawdzono hasła", $"{login}: plugin {id} nie działa. Włącz go albo ustaw hasło na stronie Użytkownicy.");
            return false;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await Task.Run(() => run.Plugin.CheckPasswordAsync(login, password, limit.Token)).WaitAsync(limit.Token); }
        catch (Exception e)
        {
            await events.WriteAsync("warning", "plugins", "Nie sprawdzono hasła", $"{login}: {(e is OperationCanceledException ? "brak odpowiedzi w ciągu 15 sekund." : e.Message)}");
            return false;
        }
    }

    async Task<string?> AskAsync(string id, string question, CancellationToken stop)
    {
        if (!_running.TryGetValue(id, out var run)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, stop);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await Task.Run(() => run.Plugin.OnAskedAsync(question, limit.Token)).WaitAsync(limit.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new PluginException($"Plugin {run.Info.Name} nie odpowiedział."); }
    }

    async Task<int> LiveAsync() => (await identity.LiveSessionsAsync()).Count;
    Task<List<UserInfo>> UsersAsync() => identity.AccountsAsync();

    public async Task<object> PageAsync(string id, PageRequest request, CancellationToken cancel)
    {
        if (!_running.TryGetValue(id, out var run)) throw new PluginException("Ten plugin nie działa. Włącz go na stronie Pluginy.");
        if (!run.HasPage) throw new PluginException("Ten plugin nie ma własnej strony.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { return new { name = run.Info.Name, html = await Task.Run(() => run.Plugin.PageAsync(request, limit.Token)).WaitAsync(limit.Token) ?? "" }; }
        catch (Exception e) { throw new PluginException(e is OperationCanceledException ? "Strona pluginu nie odpowiedziała w ciągu 30 sekund." : "Błąd strony pluginu: " + e.Message); }
    }

    async Task<bool> AddUserAsync(string id, string login, string name, IReadOnlyCollection<string>? libraries)
    {
        if (login.Length is 0 or > 64 || login.Trim() != login || login.Any(char.IsControl)) throw new PluginException($"Nieprawidłowy login: „{login}”.");
        var wanted = libraries?.Select(JellyfinCatalog.Fold).ToHashSet();
        var allowed = wanted == null ? null : (await db.GetLibrariesAsync()).Where(l => wanted.Contains(JellyfinCatalog.Fold(l.Name))).Select(l => l.Id).ToList();
        if (await identity.AddPluginUserAsync(login, name.Length > 80 ? name[..80] : name, id, allowed) == null) return false;
        await events.WriteAsync("information", "auth", "Dodano konto z pluginu", $"{login}; plugin: {id}");
        return true;
    }

    async Task<int> AddWatchedAsync(string login, IEnumerable<WatchedItem> watched, string source) =>
        await catalog.ImportWatchedAsync(await identity.UserIdAsync(login) ?? throw new PluginException($"Nie ma konta „{login}”."), watched, source);

    async Task<HashSet<long>> WatchedAsync(string? user) => await catalog.WatchedAsync(user) ?? throw new PluginException($"Nie ma konta „{user}”.");
    Task<JsonElement?> TmdbAsync(string path, CancellationToken stop) => services.GetRequiredService<TmdbMetadata>().AskAsync(path, stop);

    /// <summary>Null when nothing was found or the plugin that found it does not work now.</summary>
    public async Task<(long Start, long End)?> SegmentAsync(long mediaId, long size, bool credits) => (await intros.GetAsync(mediaId, size, credits)).Where(x => _running.ContainsKey(x.Plugin)).Select(x => ((long, long)?)(x.Start, x.End)).FirstOrDefault();

    async Task<MediaRow> RowAsync(long mediaId) => (await catalog.GetAsync()).ById.GetValueOrDefault(Ids.Media(mediaId))?.Row ?? throw new PluginException($"Nie ma filmu o numerze {mediaId}.");

    async Task SetSegmentAsync(string id, long mediaId, TimeSpan? start, TimeSpan? end, bool credits)
    {
        if (start is { } s && end is { } e && (s < TimeSpan.Zero || e <= s)) throw new ArgumentException(credits ? "Koniec napisów końcowych musi być po ich początku." : "Koniec czołówki musi być po jej początku.");
        await intros.SetAsync(id, mediaId, (await RowAsync(mediaId)).Size, start, end, credits);
    }

    async Task<List<MediaItem>> MediaAsync()
    {
        var snapshot = await catalog.GetAsync();
        var libraries = snapshot.Libraries.ToDictionary(l => l.Id, l => l.Name);
        return snapshot.Movies.Concat(snapshot.Series.SelectMany(s => s.Episodes)).Select(e => new MediaItem(e.Row.Id, e.Type == "Movie" ? "movie" : "episode", e.Name, e.Series?.Name, e.SeasonNumber, e.Number, e.Row.Year,
            e.Overview ?? e.Row.Overview, e.Row.Poster, e.Genres, e.Row.Rating, e.Row.TmdbId, e.Row.ImdbId, libraries.GetValueOrDefault(e.Row.LibraryId, ""), e.Row.Path, e.Row.Size, e.Ticks is { } t ? TimeSpan.FromTicks(t) : null, e.Added)).ToList();
    }

    sealed class Api(PluginHost host, string id, string data, PluginInfo info, Dictionary<string, string> settings, string serverName, HttpClient http) : IKinora
    {
        public string ServerName => serverName;
        public string ServerVersion => AppInfo.Version;
        public string DataFolder => data;
        public HttpClient Http => http;
        public string Setting(string key) => settings.TryGetValue(key, out var v) ? v : info.Settings.FirstOrDefault(s => s.Key == key)?.Default ?? "";
        public bool IsOn(string key) => Setting(key) == "true";
        public async Task<IReadOnlyList<MediaItem>> GetMediaAsync() => await host.MediaAsync();
        public async Task<IReadOnlySet<long>> GetWatchedAsync(string? user) => await host.WatchedAsync(user);
        public Task<JsonElement?> TmdbAsync(string path, CancellationToken stop) => host.TmdbAsync(path, stop);
        public async Task<IReadOnlyList<UserInfo>> GetUsersAsync() => await host.UsersAsync();
        public Task<bool> AddUserAsync(string login, string name, IReadOnlyCollection<string>? libraries) => host.AddUserAsync(id, login, name, libraries);
        public Task<int> AddWatchedAsync(string login, IEnumerable<WatchedItem> watched, string source) => host.AddWatchedAsync(login, watched, source);
        public async Task<bool> IsAnyoneWatchingAsync() => (await host.LiveAsync()) > 0;
        public async Task<short[]> ReadAudioAsync(long mediaId, TimeSpan from, TimeSpan length, int samplesPerSecond, CancellationToken stop) => await PluginAudio.ReadAsync((await host.RowAsync(mediaId)).Path, from, length, samplesPerSecond, stop);
        public Task SetIntroAsync(long mediaId, TimeSpan? start, TimeSpan? end) => host.SetSegmentAsync(id, mediaId, start, end, false);
        public Task SetCreditsAsync(long mediaId, TimeSpan? start, TimeSpan? end) => host.SetSegmentAsync(id, mediaId, start, end, true);
        public Task<string?> AskPluginAsync(string plugin, string question, CancellationToken stop) => host.AskAsync(plugin, question, stop);
        public Task LogAsync(string title, string? detail, bool warning) => host.LogAsync(warning ? "warning" : "information", "plugins", title, $"{info.Name}{(detail == null ? "" : ": " + detail)}");
        public override string ToString() => id;
    }
}

static class PluginAdmin
{
    sealed record InstallRequest(string? Url);
    sealed record PageBody(string? Action, Dictionary<string, string>? Values);

    public static void MapPluginAdmin(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1/admin/plugins"); // guarded by AdminRoutes
        var host = app.Services.GetRequiredService<PluginHost>();
        async Task<IResult> Try(Func<Task<object>> work) { try { return Results.Ok(await work()); } catch (PluginException e) { return Results.BadRequest(new { error = e.Message }); } }

        api.MapGet("", async () => Results.Ok(await host.ListAsync()));
        api.MapPost("/install", (InstallRequest r, CancellationToken cancel) => Try(() => host.InstallGitHubAsync(r.Url, cancel)));
        api.MapPost("/upload", (string name, HttpContext c) => Try(async () =>
        {
            if (c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = PluginHost.MaxBytes + 1000;
            if (c.Request.ContentLength > PluginHost.MaxBytes) throw new PluginException("Plik jest za duży. Limit to 50 MB.");
            return await host.InstallFileAsync(name, await PluginHost.ReadAsync(c.Request.Body, c.RequestAborted), c.RequestAborted);
        }));
        api.MapPost("/examples/{id}", (string id, CancellationToken cancel) => Try(() => host.InstallExampleAsync(id, cancel)));
        api.MapPost("/{id}/update", (string id, CancellationToken cancel) => Try(() => host.UpdateAsync(id, cancel)));
        api.MapPut("/{id}/enabled", (string id, SetEnabledRequest r) => Try(async () => new { error = await host.EnableAsync(id, r.Enabled) }));
        api.MapPut("/{id}/settings", (string id, Dictionary<string, string?> r) => Try(async () => new { error = await host.ConfigureAsync(id, r) }));
        api.MapPost("/{id}/choices", (string id, Dictionary<string, string?> r, CancellationToken cancel) => Try(() => host.ChoicesAsync(id, r, cancel)));
        api.MapPost("/{id}/page", (string id, PageBody r, CancellationToken cancel) => Try(() => host.PageAsync(id, new(r.Action ?? "", r.Values ?? []), cancel)));
        api.MapDelete("/{id}", (string id) => Try(async () => { await host.DeleteAsync(id); return new { status = "deleted" }; }));
    }
}
