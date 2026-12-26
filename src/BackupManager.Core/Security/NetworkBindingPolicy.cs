using System.Net;

namespace BackupManager.Core.Security;

/// <summary>Outcome of evaluating the network binding configuration.</summary>
public sealed record NetworkBindingDecision(bool IsAllowed, string Scheme, IReadOnlyList<string> Errors)
{
    public bool RequiresTls => Scheme == "https";
}

/// <summary>
/// Pure policy for the listen address. Loopback binds use HTTP. Any non-loopback bind is LAN access:
/// it must be explicitly enabled and requires TLS (Requirements 13.1, 13.2).
/// </summary>
public static class NetworkBindingPolicy
{
    public static bool IsLoopback(string? address)
        => !string.IsNullOrWhiteSpace(address)
           && (address.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || (IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip)));

    public static NetworkBindingDecision Evaluate(string? address, bool lanAccessEnabled, bool tlsConfigured)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(address))
        {
            errors.Add("ListenAddress must not be empty.");
            return new(false, "http", errors);
        }
        if (IsLoopback(address))
            return new(true, "http", errors);

        if (!IPAddress.TryParse(address, out _))
            errors.Add("ListenAddress must be an IP address or 'localhost'.");
        if (!lanAccessEnabled)
            errors.Add("ListenAddress is not loopback; set LanAccessEnabled to allow LAN access.");
        if (!tlsConfigured)
            errors.Add("LAN access requires TLS; configure a TLS certificate.");
        return new(errors.Count == 0, "https", errors);
    }

    public static string BuildUrl(string scheme, string address, int port)
        => $"{scheme}://{(address.Contains(':') ? $"[{address}]" : address)}:{port}";
}
