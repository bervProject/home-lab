using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using BackupManager.Core.Backup;
using BackupManager.Core.Bucket;
using BackupManager.Core.Configuration;
using BackupManager.Core.Encryption;
using BackupManager.Core.Jobs;
using BackupManager.Core.Logging;
using BackupManager.Core.Notifications;
using BackupManager.Core.Rules;
using BackupManager.Core.Scanning;
using BackupManager.Core.Security;
using BackupManager.Core.Settings;
using BackupManager.Core.Storage;
using BackupManager.Core.Volumes;
using BackupManager.Host.Security;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Serilog;

namespace BackupManager.Host.Wiring;

/// <summary>Central wiring of the Core services into the host.</summary>
public static class BackupManagerServiceExtensions
{
    /// <summary>
    /// Registers every Core service. Nothing here contacts AWS: the S3 client is built on first use from the settings
    /// (<see cref="S3Connection"/>), so the host starts without credentials. Requires the database, the settings store
    /// and its repository to be registered (AddBackupManagerDatabase, AddBackupManagerSettings, AddEfSettingRepository).
    /// </summary>
    public static IServiceCollection AddBackupManagerCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.Configure<JobRunnerOptions>(configuration.GetSection(JobRunnerOptions.SectionName));

        // Secrets, volumes, rules, encryption, alerts.
        services.AddSecretRegistry();
        services.AddVolumeProvider();
        services.AddBackupRules();
        services.AddBackupManagerEncryption();
        services.AddBackupManagerNotifications();
        services.AddSingleton<RestoreService>();

        // S3: one shared connection, exposed through the three narrow interfaces the Core uses.
        services.AddSingleton<S3UploadOptions>();
        services.AddSingleton<IUploadSessionStore, EfUploadSessionStore>();
        services.AddSingleton<BandwidthLimiter>(sp => new BandwidthLimiter(sp.GetRequiredService<S3UploadOptions>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<S3Connection>();
        services.AddSingleton<ConfiguredS3>();
        services.AddSingleton<IS3Client>(sp => sp.GetRequiredService<ConfiguredS3>());
        services.AddSingleton<IS3ObjectReader>(sp => sp.GetRequiredService<ConfiguredS3>());
        services.AddSingleton<IS3ObjectStore>(sp => sp.GetRequiredService<ConfiguredS3>());
        services.AddSingleton<IS3Uploader>(sp => new S3Uploader(
            sp.GetRequiredService<IS3Client>(),
            sp.GetRequiredService<IUploadSessionStore>(),
            sp.GetRequiredService<S3UploadOptions>(),
            sp.GetRequiredService<BandwidthLimiter>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IBucketSetup, ConfiguredBucketSetup>();

        // Job engine, handlers, triggers.
        services.AddJobEngine();
        services.AddBackupJobHandler();
        services.AddScanJobHandler();
        services.AddScheduler();
        services.AddWatcher();
        return services;
    }

    /// <summary>
    /// Serilog with secret redaction: every event passes through <see cref="RedactingSink"/> before it reaches the
    /// configured sinks (Requirement 13.7). Secrets enter the registry through <see cref="ISettingsStore"/>.
    /// </summary>
    public static void ConfigureRedactedLogging(LoggerConfiguration logger, IConfiguration configuration, IServiceProvider services)
        => logger
            .MinimumLevel.Verbose() // the wrapped logger applies the configured levels
            .WithSecretRedaction(services.GetRequiredService<ISecretRegistry>(), inner => inner
                .ReadFrom.Configuration(configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext());

    /// <summary>
    /// Loopback: plain HTTP on the configured address. Any other address needs LAN access enabled and a TLS certificate,
    /// and then Kestrel listens with HTTPS only (Requirements 13.1, 13.2). An explicit --urls or ASPNETCORE_URLS wins.
    /// </summary>
    public static void ConfigureBinding(this WebApplicationBuilder builder, BackupManagerOptions options)
    {
        if (!string.IsNullOrEmpty(builder.Configuration["urls"])) return;

        var decision = NetworkBindingPolicy.Evaluate(
            options.ListenAddress, options.LanAccessEnabled, !string.IsNullOrWhiteSpace(options.TlsCertificatePath));
        if (!decision.IsAllowed)
            throw new InvalidOperationException("Invalid network binding: " + string.Join(" ", decision.Errors));

        if (!decision.RequiresTls)
        {
            builder.WebHost.UseUrls(options.ListenUrl);
            return;
        }

        var password = builder.Configuration["BackupManager:TlsCertificatePassword"];
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(options.TlsCertificatePath!, password);
        var address = IPAddress.Parse(options.ListenAddress);
        builder.WebHost.ConfigureKestrel(k => k.Listen(address, options.Port, l =>
        {
            l.Protocols = HttpProtocols.Http1AndHttp2;
            l.UseHttps(certificate);
        }));
    }

    /// <summary>
    /// Run once after migration: applies persisted settings that live outside the database (upload limit) and loads known
    /// secrets so the redaction registry knows them before the first request. Never contacts AWS.
    /// </summary>
    public static async Task InitializeBackupManagerAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        var logger = services.GetRequiredService<ILogger<S3Connection>>();
        var settings = services.GetRequiredService<ISettingsStore>();
        var registry = services.GetRequiredService<ISecretRegistry>();

        // The AWS secret values come from the environment or a shared profile. Mask the ones we can see.
        registry.Register(Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY"));
        registry.Register(Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN"));
        registry.Register(services.GetRequiredService<IConfiguration>()["BackupManager:TlsCertificatePassword"]);

        foreach (var key in new[]
                 {
                     NotificationSettingKeys.TelegramBotToken, MasterKeyService.SettingKey,
                     AuthenticationExtensions.PasswordHashKey,
                 })
        {
            try { await settings.GetSecretAsync(key, ct); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                logger.LogWarning("Secret setting {Key} could not be loaded: {Reason}", key, ex.GetType().Name);
            }
        }

        if (long.TryParse(await settings.GetAsync(AwsSettingKeys.BandwidthLimit, ct), out var limit))
            services.GetRequiredService<S3UploadOptions>().BandwidthLimitBytesPerSecond = limit;
    }
}
