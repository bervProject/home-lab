namespace BackupManager.Core.Settings;

/// <summary>
/// Raw persistence of Setting rows (Key/Value). The EF Core implementation over the
/// <c>Setting</c> entity (task 2.1) plugs in here. Values are opaque to the repository.
/// </summary>
public interface ISettingRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<bool> RemoveAsync(string key, CancellationToken ct = default);
}
