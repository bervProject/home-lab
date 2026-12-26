using BackupManager.Core.Configuration;
using Microsoft.Extensions.Configuration;

namespace BackupManager.Tests;

public class OptionsBindingTests
{
    [Fact]
    public void Defaults_listen_on_loopback()
    {
        var options = new BackupManagerOptions();

        Assert.True(options.IsLoopback);
        Assert.Equal("http://127.0.0.1:5080", options.ListenUrl);
        Assert.Equal(TimeSpan.FromDays(7), options.GracePeriod);
    }

    [Fact]
    public void Binds_listen_address_concurrency_and_grace_period()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BackupManager:ListenAddress"] = "0.0.0.0",
            ["BackupManager:Port"] = "6000",
            ["BackupManager:ConcurrencyLimit"] = "4",
            ["BackupManager:GracePeriod"] = "3.00:00:00",
        }).Build();

        var options = config.GetSection(BackupManagerOptions.SectionName).Get<BackupManagerOptions>()!;

        Assert.Equal("0.0.0.0", options.ListenAddress);
        Assert.Equal(6000, options.Port);
        Assert.Equal(4, options.ConcurrencyLimit);
        Assert.Equal(TimeSpan.FromDays(3), options.GracePeriod);
        Assert.False(options.IsLoopback);
    }

    [Fact]
    public void Validator_rejects_invalid_values()
    {
        var result = new BackupManagerOptionsValidator().Validate(null,
            new BackupManagerOptions { ConcurrencyLimit = 0, GracePeriod = TimeSpan.FromDays(-1) });

        Assert.True(result.Failed);
    }
}
