using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace KINORA.Server;

/// <summary>
/// The real address of somebody who comes through a reverse proxy. X-Forwarded-For is believed only when it was sent
/// by a proxy the administrator named; anybody else could write any address there.
/// </summary>
public sealed class TrustedProxies
{
    public const string Setting = "trusted_proxies";
    record Seen(string Forwarded, string? Host, DateTime At);
    readonly ConcurrentDictionary<IPAddress, Seen> seen = new();
    volatile IPNetwork[] networks = [];

    public string[] Addresses => networks.Select(Text).ToArray();
    static string Text(IPNetwork n) => n.PrefixLength == n.BaseAddress.GetAddressBytes().Length * 8 ? n.BaseAddress.ToString() : n.ToString();

    /// <summary>Accepts addresses and ranges like 172.16.0.0/12. Returns the first one that makes no sense, or null.</summary>
    public string? Set(IEnumerable<string> addresses)
    {
        var parsed = new List<IPNetwork>();
        foreach (var text in addresses.Select(a => (a ?? "").Trim()).Where(a => a.Length > 0))
        {
            IPNetwork network;
            if (text.Contains('/'))
            {
                // A range this wide would mean trusting the whole internet.
                if (!IPNetwork.TryParse(text, out network) || network.PrefixLength < 8) return text;
            }
            else if (IPAddress.TryParse(text, out var one)) { one = Plain(one); network = new IPNetwork(one, one.GetAddressBytes().Length * 8); }
            else return text;
            if (!parsed.Contains(network)) parsed.Add(network);
        }
        networks = parsed.ToArray();
        return null;
    }

    static IPAddress Plain(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
    bool Trusted(IPAddress a) => networks.Any(n => n.Contains(a));

    /// <summary>Run before everything else: from here on RemoteIpAddress is the real one.</summary>
    public void Apply(HttpContext ctx)
    {
        if (ctx.Connection.RemoteIpAddress is not { } peer) return;
        ctx.Connection.RemoteIpAddress = peer = Plain(peer);
        var header = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (header.Length == 0) return;
        Remember(peer, header, ctx.Request.Host.Value);
        if (!Trusted(peer)) return;
        // Every proxy appends the address it saw, so only the end of the list is certain: from the right, the first one that is not our proxy.
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries).Reverse())
        {
            if (!IPEndPoint.TryParse(part, out var point)) return;
            var address = Plain(point.Address);
            ctx.Connection.RemoteIpAddress = address;
            if (!Trusted(address)) return;
        }
    }

    void Remember(IPAddress peer, string header, string? host)
    {
        // Only a proxy at home is worth suggesting, and a stranger must not fill the memory.
        if (!Local(peer) || (seen.Count >= 20 && !seen.ContainsKey(peer))) return;
        static string? Short(string? v) => v is { Length: > 100 } ? v[..100] : v;
        seen[peer] = new(Short(header)!, Short(host), DateTime.UtcNow);
    }

    static bool Local(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6UniqueLocal || a.IsIPv6LinkLocal;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and < 128);
    }

    public object View() => new
    {
        addresses = Addresses,
        seen = seen.OrderByDescending(s => s.Value.At).Select(s => new { address = s.Key.ToString(), forwarded = s.Value.Forwarded, host = s.Value.Host, atUtc = s.Value.At, trusted = Trusted(s.Key) })
    };
}

public record TrustedProxiesUpdate(List<string>? Addresses);
