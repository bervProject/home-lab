using System.ComponentModel.DataAnnotations;

namespace BackupManager.Core.Configuration;

/// <summary>Application settings bound from the "BackupManager" configuration section.</summary>
public sealed class BackupManagerOptions
{
    public const string SectionName = "BackupManager";

    /// <summary>Address the host listens on. Loopback by default (Requirement 13.1).</summary>
    [Required]
    public string ListenAddress { get; set; } = "127.0.0.1";

    /// <summary>Opt-in for binding to a non-loopback address. Requires TLS (Requirement 13.2).</summary>
    public bool LanAccessEnabled { get; set; }

    /// <summary>Path of the TLS certificate (PFX) used when LAN access is enabled.</summary>
    public string? TlsCertificatePath { get; set; }

    [Range(1, 65535)]
    public int Port { get; set; } = 5080;

    /// <summary>Maximum number of jobs that run at the same time.</summary>
    [Range(1, 64)]
    public int ConcurrencyLimit { get; set; } = 2;

    /// <summary>Time between a Content_Object becoming unreferenced and its deletion. Initial default is 7 days.</summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Path of the SQLite database file. Relative paths resolve against the working directory.</summary>
    [Required]
    public string DatabasePath { get; set; } = "data/backup-manager.db";

    /// <summary>The URL the host binds to.</summary>
    public string ListenUrl => $"http://{(ListenAddress.Contains(':') ? $"[{ListenAddress}]" : ListenAddress)}:{Port}";

    /// <summary>True when the listen address is a loopback address.</summary>
    public bool IsLoopback =>
        ListenAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(ListenAddress, out var ip) && System.Net.IPAddress.IsLoopback(ip));
}
