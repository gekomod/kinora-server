using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace KINORA.Server;

/// <summary>
/// Signing in with a code: a TV shows six digits, a person who is already signed in types them, and the TV gets its own token.
/// Requests live in memory only and expire after ten minutes.
/// </summary>
public sealed class QuickConnect
{
    public sealed class Request
    {
        public required string Secret, Code, Device, App, Version, Address;
        public string? DeviceId;
        public DateTime Added = DateTime.UtcNow;
        public long? UserId;
    }

    static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    readonly ConcurrentDictionary<string, Request> _requests = new();
    readonly object _lock = new();

    /// <summary>Null when one address, or everybody together, asks for too many codes.</summary>
    public Request? Start(string device, string app, string version, string address, string? deviceId = null)
    {
        lock (_lock)
        {
            foreach (var old in _requests.Values.Where(r => DateTime.UtcNow - r.Added > Life)) _requests.TryRemove(old.Secret, out _);
            if (_requests.Count >= 200 || _requests.Values.Count(r => r.Address == address) >= 20) return null;
            string code;
            do code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6"); while (_requests.Values.Any(r => r.Code == code));
            var request = new Request { Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Code = code, Device = Cut(device), App = Cut(app), Version = Cut(version), Address = address, DeviceId = deviceId };
            return _requests[request.Secret] = request;
        }
    }

    static string Cut(string s) => s.Length > 60 ? s[..60] : s;

    public Request? BySecret(string? secret) => secret != null && _requests.TryGetValue(secret, out var r) && DateTime.UtcNow - r.Added <= Life ? r : null;

    /// <summary>A request that waits for approval.</summary>
    public Request? ByCode(string? code)
    {
        var digits = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        return _requests.Values.FirstOrDefault(r => r.Code == digits && r.UserId == null && DateTime.UtcNow - r.Added <= Life);
    }

    /// <summary>The approved request, once: the secret stops working afterwards.</summary>
    public Request? Take(string? secret) => BySecret(secret) is { UserId: not null } r && _requests.TryRemove(r.Secret, out var taken) ? taken : null;
}
public sealed record QuickConnectCode(string? Code, long? UserId);
