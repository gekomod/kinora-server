using System.Globalization;
using System.Text.RegularExpressions;

namespace KINORA.Server;

record BackupCopyFolder(string? Folder);

/// <summary>Copies every backup to a second folder, meant for another computer, so a broken disk does not take the database together with its backups.</summary>
sealed class BackupCopy(Database db, EventLogStore events, string dataDirectory)
{
    const string Folder = "backup_copy_folder", Last = "backup_copy_last";
    const int Keep = 30;
    readonly SemaphoreSlim one = new(1);
    volatile string? error;

    public async Task<string> FolderAsync() => await db.GetSettingAsync(Folder) ?? "";
    public async Task<object> ViewAsync() => new { folder = await FolderAsync(), lastUtc = await db.GetSettingAsync(Last), error };

    /// <summary>Returns what is wrong with the folder, or null after saving it. Empty turns the copies off.</summary>
    public async Task<string?> SetAsync(string? folder)
    {
        folder = (folder ?? "").Trim();
        if (folder.Length > 0)
        {
            if (!Path.IsPathFullyQualified(folder)) return "Podaj pełną ścieżkę, np. /kopie.";
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (await LimitAsync(() => Problem(folder)) is { } wrong) return wrong;
        }
        await db.SetSettingAsync(Folder, folder);
        await db.SetSettingAsync(Last, "");
        error = null;
        return null;
    }

    /// <summary>Never throws: the backup on this computer is already done. False when the copy failed.</summary>
    public async Task<bool> CopyAsync(string file)
    {
        var folder = await FolderAsync();
        if (folder.Length == 0) return true;
        var wrong = await LimitAsync(() =>
        {
            if (Problem(folder) is { } problem) return problem;
            var target = Path.Combine(folder, Path.GetFileName(file));
            var part = target + ".part";
            using (var from = File.OpenRead(file)) using (var to = File.Create(part)) { from.CopyTo(to); to.Flush(true); }
            if (new FileInfo(part).Length != new FileInfo(file).Length) return "Kopia jest niepełna.";
            File.Move(part, target, true);
            // Only automatic copies made by this server are ever removed.
            foreach (var old in new DirectoryInfo(folder).EnumerateFiles("kinora-automatic-*.db").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Keep)) old.Delete();
            return null;
        });
        error = wrong;
        if (wrong is null) await db.SetSettingAsync(Last, DateTimeOffset.UtcNow.ToString("O"));
        else await events.WriteAsync("error", "backup", "Kopia bazy nie trafiła do drugiego folderu", $"{folder}: {wrong}");
        return wrong is null;
    }

    /// <summary>A network folder of a computer that is turned off can block for ever, so nobody waits longer than a minute and nothing else starts meanwhile.</summary>
    async Task<string?> LimitAsync(Func<string?> work)
    {
        const string busy = "Folder nie odpowiada. Sprawdź, czy drugi komputer jest włączony.";
        if (!await one.WaitAsync(TimeSpan.FromSeconds(5))) return busy;
        var task = Task.Run(() =>
        {
            try { return work(); }
            catch (UnauthorizedAccessException) { return "Serwer nie może zapisywać w tym folderze. W Dockerze folder musi należeć do użytkownika 1000:1000 i nie mieć „:ro”."; }
            catch (Exception e) { return e.Message; }
            finally { one.Release(); }
        });
        return await Task.WhenAny(task, Task.Delay(TimeSpan.FromMinutes(1))) == task ? await task : busy;
    }

    string? Problem(string folder)
    {
        if (!Directory.Exists(folder)) return "Serwer nie widzi tego folderu. W Dockerze dodaj go w „volumes” w docker-compose.yml.";
        var data = Path.GetFullPath(dataDirectory);
        if ((folder + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(data) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return "Ten folder leży w danych serwera. Wybierz folder na innym komputerze.";
        if (OperatingSystem.IsLinux())
        {
            var (device, mount) = Device(folder);
            if (AppInfo.InContainer && mount == "/") return "Ten folder nie jest podłączony do kontenera. Dodaj go w „volumes” w docker-compose.yml.";
            if (Disk(device) == Disk(Device(data).Device)) return "Ten folder leży na tym samym dysku co baza. Sprawdź, czy folder z drugiego komputera jest podłączony, i uruchom kontener ponownie.";
        }
        var probe = Path.Combine(folder, ".kinora-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(probe, "");
        File.Delete(probe);
        return null;
    }

    /// <summary>Partitions of one disk fail together, so a partition counts as its disk. A network folder has no block device and stays as it is.</summary>
    static string Disk(string device)
    {
        try
        {
            var block = "/sys/dev/block/" + device;
            return File.Exists(block + "/partition") && Path.GetDirectoryName(new DirectoryInfo(block).ResolveLinkTarget(true)?.FullName) is { } disk ? File.ReadAllText(Path.Combine(disk, "dev")).Trim() : device;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return device; }
    }

    /// <summary>Without this check an unmounted network folder would quietly put the copies on the disk they should protect against.</summary>
    static (string Device, string Mount) Device(string path)
    {
        var best = (Device: "", Mount: "");
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
        {
            var f = line.Split(' ');
            if (f.Length < 5) continue;
            var mount = Regex.Unescape(Regex.Replace(f[4], @"\\([0-7]{3})", m => @"\x" + Convert.ToInt32(m.Groups[1].Value, 8).ToString("x2", CultureInfo.InvariantCulture)));
            if ((path == mount || mount == "/" || path.StartsWith(mount + "/", StringComparison.Ordinal)) && mount.Length >= best.Mount.Length) best = (f[2], mount);
        }
        return best;
    }
}
