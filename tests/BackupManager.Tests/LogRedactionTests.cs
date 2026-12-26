using BackupManager.Core.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BackupManager.Tests;

public class LogRedactionTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record Creds(string User, string Token);

    private static (ILogger Log, CaptureSink Sink, SecretRegistry Registry) Create()
    {
        var registry = new SecretRegistry();
        var sink = new CaptureSink();
        var log = new LoggerConfiguration()
            .WithSecretRedaction(registry, inner => inner.WriteTo.Sink(sink))
            .CreateLogger();
        return (log, sink, registry);
    }

    [Fact]
    public void Masks_secret_in_template_properties_structures_and_exceptions()
    {
        var (log, sink, registry) = Create();
        const string secret = "s3cr3t-token-123";
        registry.Register(secret);

        log.Error(new InvalidOperationException($"failed with {secret}"),
            $"literal {secret} in template and {{Value}} {{@Creds}} {{List}}",
            $"x{secret}y", new Creds("bob", secret), new[] { secret, "ok" });

        var e = Assert.Single(sink.Events);
        var all = e.RenderMessage() + e.MessageTemplate.Text + e.Exception + string.Join("|", e.Properties.Values);
        Assert.DoesNotContain(secret, all);
        Assert.Contains(SecretRegistry.Mask, e.RenderMessage());
        Assert.Contains("bob", all);
    }

    [Fact]
    public void Leaves_events_untouched_when_no_secret_present_and_ignores_blank_secrets()
    {
        var (log, sink, registry) = Create();
        registry.Register("");
        registry.Register("   ");
        registry.Register(null);

        log.Information("hello {Name}", "world");

        Assert.Equal("\"world\"", sink.Events.Single().Properties["Name"].ToString());
        Assert.Equal("hello \"world\"", sink.Events.Single().RenderMessage());
    }

    [Fact]
    public void Longer_secret_containing_shorter_secret_is_fully_masked()
    {
        var registry = new SecretRegistry();
        registry.Register("abc");
        registry.Register("abcdef");
        Assert.Equal("***", registry.Redact("abcdef"));
    }
}
