using System.Text.Json;
using BackupManager.Core.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace BackupManager.Core.Volumes;

/// <summary>Applies the user's manual external flag on top of an OS-specific provider.</summary>
public sealed class ManualExternalFlagVolumeProvider(IVolumeProvider inner, IManualExternalVolumes manual) : IVolumeProvider
{
    public async Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
    {
        var volumes = await inner.ListVolumesAsync(ct);
        var flagged = await manual.GetAsync(ct);
        return volumes.Select(v => v.IsExternal || flagged.Contains(v.FsUuid) ? v with { IsExternal = true } : v).ToList();
    }
}

/// <summary>Stores manual external flags as a JSON array in the settings store.</summary>
public sealed class SettingsManualExternalVolumes(ISettingsStore settings) : IManualExternalVolumes
{
    public const string SettingKey = "volumes.manualExternal";

    public async Task<IReadOnlySet<string>> GetAsync(CancellationToken ct = default)
    {
        var json = await settings.GetAsync(SettingKey, ct);
        if (string.IsNullOrWhiteSpace(json)) return new HashSet<string>();
        return JsonSerializer.Deserialize<HashSet<string>>(json) ?? [];
    }

    public async Task SetAsync(string fsUuid, bool isExternal, CancellationToken ct = default)
    {
        var set = new HashSet<string>(await GetAsync(ct));
        if (isExternal) set.Add(fsUuid); else set.Remove(fsUuid);
        await settings.SetAsync(SettingKey, JsonSerializer.Serialize(set), ct);
    }
}

public static class VolumeServiceCollectionExtensions
{
    /// <summary>Selects the OS-specific provider at startup and wraps it with the manual external flag.</summary>
    public static IServiceCollection AddVolumeProvider(this IServiceCollection services)
    {
        services.AddSingleton<IManualExternalVolumes, SettingsManualExternalVolumes>();
        services.AddSingleton<IVolumeProvider>(sp =>
        {
            IVolumeProvider os = OperatingSystem.IsWindows() ? new WindowsVolumeProvider()
                : OperatingSystem.IsLinux() ? new LinuxVolumeProvider()
                : throw new PlatformNotSupportedException("Volume discovery supports Windows and Linux only.");
            return new ManualExternalFlagVolumeProvider(os, sp.GetRequiredService<IManualExternalVolumes>());
        });
        return services;
    }
}
