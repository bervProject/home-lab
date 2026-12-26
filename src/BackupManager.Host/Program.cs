using BackupManager.Core;
using BackupManager.Core.Configuration;
using BackupManager.Core.Data;
using BackupManager.Core.Settings;
using BackupManager.Host;
using BackupManager.Host.Hubs;
using BackupManager.Host.Api;
using BackupManager.Host.Security;
using BackupManager.Host.Wiring;
using Serilog;

Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Run as a Windows Service or under systemd when started by the service manager (Requirements 14.1, 14.2).
    builder.Host.UseWindowsService();
    builder.Host.UseSystemd();

    // Every log event passes through the secret redactor before it reaches a sink (Requirement 13.7).
    builder.Host.UseSerilog((context, services, logger) =>
        BackupManagerServiceExtensions.ConfigureRedactedLogging(logger, context.Configuration, services));

    builder.Services.AddBackupManagerOptions(builder.Configuration);

    var options = builder.Configuration
        .GetSection(BackupManagerOptions.SectionName)
        .Get<BackupManagerOptions>() ?? new BackupManagerOptions();

    builder.Services.AddBackupManagerDatabase(options.DatabasePath);
    builder.Services.AddBackupManagerSettings(builder.Configuration["BackupManager:KeyDirectory"]).AddEfSettingRepository();
    builder.Services.AddBackupManagerAuthentication();
    builder.Services.AddBackupManagerCore(builder.Configuration);
    builder.Services.AddJobsHub();

    // Loopback by default over HTTP (Requirement 13.1). LAN access needs HTTPS (Requirement 13.2).
    // An explicit --urls or ASPNETCORE_URLS overrides this.
    builder.ConfigureBinding(options);

    var app = builder.Build();

    await app.Services.MigrateBackupManagerDatabaseAsync();
    await app.Services.InitializeBackupManagerAsync();

    app.UseSerilogRequestLogging();
    app.UseSpaHosting(); // public SPA assets, served before authentication
    app.UseBackupManagerAuthentication();
    app.MapAuthEndpoints();
    app.MapBackupManagerApi();
    app.MapJobsHub();
    app.MapGet("/healthz", () => Results.Ok()).AllowAnonymous();
    app.MapSpaFallback(); // keep last: index.html for client-side routes

    app.Run();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;

public partial class Program;
