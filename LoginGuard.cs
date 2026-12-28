using System.Net;
using System.Net.Sockets;

namespace KINORA.Server;

/// <summary>
/// Stops password guessing. One address may miss the password of one account 5 times and of all accounts together 20 times,
/// then it waits 15 minutes. The account itself is never locked, so a stranger cannot shut its owner out.
/// </summary>
sealed class LoginGuard(EventLogStore events)
{
    const int PerAccount = 5, PerAddress = 20;
    static readonly TimeSpan Wait = TimeSpan.FromMinutes(15);
    sealed class Tries { public int Count; public DateTime Until; public bool Told; }
    readonly Dictionary<(string Address, string? Login), Tries> tries = [];

    /// <summary>One IPv6 customer owns a whole /64.</summary>
    static string Name(IPAddress? a)
    {
        if (a is null) return "unknown";
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return a.AddressFamily == AddressFamily.InterNetworkV6 ? Convert.ToHexString(a.GetAddressBytes(), 0, 8) : a.ToString();
    }
    static string Account(string? login) { login = (login ?? "").Trim().ToLowerInvariant(); return login.Length > 64 ? login[..64] : login; }

    /// <summary>Counts the attempt before the password is checked, so many at once do not slip through. Returns the refusal, or null to go on.</summary>
    public async Task<IResult?> EnterAsync(HttpContext ctx, string? login)
    {
        var (address, now) = (Name(ctx.Connection.RemoteIpAddress), DateTime.UtcNow);
        TimeSpan left; bool tell;
        lock (tries)
        {
            if (tries.Count > 1000) foreach (var old in tries.Where(t => t.Value.Until <= now).Select(t => t.Key).ToList()) tries.Remove(old);
            var (all, one) = (Get((address, null), now), Get((address, Account(login)), now));
            var full = all.Count >= PerAddress ? all : one.Count >= PerAccount ? one : null;
            if (full is null)
            {
                foreach (var t in new[] { all, one }) { t.Count++; t.Until = now + Wait; }
                return null;
            }
            (left, tell) = (full.Until - now, !full.Told);
            full.Told = true;
        }
        if (tell) await events.WriteAsync("error", "auth", "Zablokowano zgadywanie hasła", $"Adres: {ctx.Connection.RemoteIpAddress}; ostatni login: {Account(login)}; blokada na 15 minut");
        var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        ctx.Response.Headers.RetryAfter = Math.Max(1, (int)left.TotalSeconds).ToString();
        return Results.Json(new { error = $"Za dużo błędnych prób. Spróbuj ponownie za {minutes} min." }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    /// <summary>The password was right, so the earlier misses were typing errors: they no longer count against the others at this address.</summary>
    public void Passed(HttpContext ctx, string? login)
    {
        var address = Name(ctx.Connection.RemoteIpAddress);
        lock (tries)
        {
            if (!tries.Remove((address, Account(login)), out var one) || !tries.TryGetValue((address, null), out var all)) return;
            if ((all.Count -= one.Count) <= 0) tries.Remove((address, null));
        }
    }

    Tries Get((string, string?) key, DateTime now) => tries.TryGetValue(key, out var t) && t.Until > now ? t : tries[key] = new() { Until = now + Wait };
}
