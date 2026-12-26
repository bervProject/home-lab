using System.Collections.Concurrent;

namespace BackupManager.Core.Settings;

/// <summary>Thread-safe in-memory <see cref="ISettingRepository"/>, used until the EF Core store is wired and in tests.</summary>
public sealed class InMemorySettingRepository : ISettingRepository
{
    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

    public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(_values.TryGetValue(key, out var v) ? v : null);

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        _values[key] = value;
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(_values.TryRemove(key, out _));
}
