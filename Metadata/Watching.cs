using System.Collections.Concurrent;

namespace KINORA.Server;

/// <summary>Whether a film is moving on somebody's screen right now. Work that reads whole films waits then, because it competes for the same disk. A paused film does not count.</summary>
static class Watching
{
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(45); // apps report every 10 seconds
    static readonly ConcurrentDictionary<string, DateTime> Seen = new();

    public static void Report(string session, bool playing) { if (playing) Seen[session] = DateTime.UtcNow; else Seen.TryRemove(session, out _); }

    public static bool Now
    {
        get
        {
            var limit = DateTime.UtcNow - Fresh;
            foreach (var (session, at) in Seen) if (at < limit) Seen.TryRemove(session, out _);
            return !Seen.IsEmpty;
        }
    }

    public static async Task QuietAsync(CancellationToken cancel = default) { while (Now) await Task.Delay(1000, cancel); }
}
