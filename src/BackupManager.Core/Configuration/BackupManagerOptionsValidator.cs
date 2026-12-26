using Microsoft.Extensions.Options;

namespace BackupManager.Core.Configuration;

public sealed class BackupManagerOptionsValidator : IValidateOptions<BackupManagerOptions>
{
    public ValidateOptionsResult Validate(string? name, BackupManagerOptions options)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ListenAddress))
            errors.Add("ListenAddress must not be empty.");
        else if (!options.IsLoopback && !System.Net.IPAddress.TryParse(options.ListenAddress, out _))
            errors.Add("ListenAddress must be an IP address or 'localhost'.");

        else
            errors.AddRange(Security.NetworkBindingPolicy.Evaluate(
                options.ListenAddress, options.LanAccessEnabled, !string.IsNullOrWhiteSpace(options.TlsCertificatePath)).Errors
                .Where(e => !e.StartsWith("ListenAddress must be an IP", StringComparison.Ordinal)));

        if (options.Port is < 1 or > 65535)
            errors.Add("Port must be between 1 and 65535.");
        if (options.ConcurrencyLimit < 1)
            errors.Add("ConcurrencyLimit must be at least 1.");
        if (options.GracePeriod < TimeSpan.Zero)
            errors.Add("GracePeriod must not be negative.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
