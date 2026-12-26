using System.Text;
using BackupManager.Core.Logging;
using FsCheck.Xunit;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BackupManager.Tests;

/// <summary>
/// Feature: local-disk-backup-manager, Property 26: Secrets never appear in logs.
/// **Validates: Requirements 13.7**
/// </summary>
public class SecretsInLogsPropertyTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record Holder(string Label, string Value, string[] Items);

    /// <summary>Turns arbitrary generated text into a distinctive secret that cannot collide with log scaffolding or the mask.</summary>
    private static string ToSecret(string? raw, int index)
    {
        var sb = new StringBuilder($"SECRET{index}_");
        foreach (var c in raw ?? "")
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    // Everything a sink could write: rendered text, template, properties (recursively), and exception text.
    private static string Dump(LogEvent e) =>
        string.Join("\n",
            e.RenderMessage(),
            e.MessageTemplate.Text,
            string.Join("|", e.MessageTemplate.Tokens.Select(t => t.ToString())),
            string.Join("|", e.Properties.Select(p => p.Key + "=" + p.Value)),
            e.Exception?.ToString() ?? "",
            e.Exception?.Message ?? "");

    [Property(MaxTest = 100)]
    public bool Registered_secrets_never_appear_in_captured_output(string[] rawSecrets, string? noise)
    {
        var secrets = (rawSecrets ?? []).Take(5).Select(ToSecret).Distinct().ToArray();
        if (secrets.Length == 0) secrets = [ToSecret(noise, 0)];

        var registry = new SecretRegistry();
        foreach (var s in secrets) registry.Register(s);

        var sink = new CaptureSink();
        var log = new LoggerConfiguration()
            .WithSecretRedaction(registry, inner => inner.WriteTo.Sink(sink))
            .CreateLogger();

        var primary = secrets[0];
        var last = secrets[^1];
        var dict = new Dictionary<string, string> { [last] = primary, ["k"] = $"v-{last}" };

        // Secret in: message template literal, scalar, structure, sequence, dictionary, exception.
        log.Error(new InvalidOperationException($"failed using {primary}", new ArgumentException(last)),
            "tmpl " + primary.Replace("{", "{{").Replace("}", "}}") + " {Scalar} {@Obj} {Seq} {@Dict} {Uri}",
            $"pre-{last}-post {noise}",
            new Holder(primary, $"x{last}", [primary, "ok"]),
            secrets,
            dict,
            new Uri("http://host/?token=" + primary));

        var e = Assert.Single(sink.Events);
        var output = Dump(e);
        return secrets.All(s => !output.Contains(s, StringComparison.Ordinal))
            && output.Contains(SecretRegistry.Mask, StringComparison.Ordinal);
    }
}
