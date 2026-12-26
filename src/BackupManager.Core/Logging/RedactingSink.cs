using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace BackupManager.Core.Logging;

/// <summary>
/// Sink decorator that masks registered secrets in the message template text, in all property values
/// (including nested structures, dictionary keys, and destructured objects), and in exception text
/// before forwarding the event to the wrapped sink (Requirement 13.7).
/// </summary>
public sealed class RedactingSink : ILogEventSink, IDisposable
{
    private readonly ISecretRegistry _registry;
    private readonly ILogEventSink _inner;

    public RedactingSink(ISecretRegistry registry, ILogEventSink inner)
    {
        _registry = registry;
        _inner = inner;
    }

    public void Emit(LogEvent logEvent)
    {
        _inner.Emit(Redact(logEvent));
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();

    private LogEvent Redact(LogEvent e)
    {
        var tokens = e.MessageTemplate.Tokens
            .Select(t => t is TextToken tt ? new TextToken(_registry.Redact(tt.Text)) : t)
            .ToList();
        var template = new MessageTemplate(_registry.Redact(e.MessageTemplate.Text), tokens);

        var properties = e.Properties
            .Select(p => new LogEventProperty(p.Key, RedactValue(p.Value)))
            .ToList();

        var exception = RedactException(e.Exception);
        return e.TraceId is { } traceId && e.SpanId is { } spanId
            ? new LogEvent(e.Timestamp, e.Level, exception, template, properties, traceId, spanId)
            : new LogEvent(e.Timestamp, e.Level, exception, template, properties);
    }

    private LogEventPropertyValue RedactValue(LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue { Value: null }:
                return value;
            case ScalarValue { Value: string s }:
                return _registry.ContainsSecret(s) ? new ScalarValue(_registry.Redact(s)) : value;
            case ScalarValue sv:
                // Non-string scalars (Uri, Guid, custom types) can still carry a secret in their text form.
                var text = sv.Value!.ToString();
                return text is not null && _registry.ContainsSecret(text) ? new ScalarValue(_registry.Redact(text)) : value;
            case StructureValue st:
                return new StructureValue(
                    st.Properties.Select(p => new LogEventProperty(p.Name, RedactValue(p.Value))),
                    st.TypeTag is null ? null : _registry.Redact(st.TypeTag));
            case SequenceValue sq:
                return new SequenceValue(sq.Elements.Select(RedactValue));
            case DictionaryValue d:
                return new DictionaryValue(d.Elements.Select(kv =>
                    new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                        (ScalarValue)RedactValue(kv.Key), RedactValue(kv.Value))));
            default:
                return value;
        }
    }

    private Exception? RedactException(Exception? ex)
    {
        if (ex is null) return null;
        var text = ex.ToString();
        return _registry.ContainsSecret(text) ? new RedactedException(_registry.Redact(text)) : ex;
    }
}

/// <summary>Stand-in for an exception whose text contained a secret. Carries only the redacted text.</summary>
public sealed class RedactedException : Exception
{
    private readonly string _text;
    public RedactedException(string redactedText) : base(redactedText) => _text = redactedText;
    public override string ToString() => _text;
}

public static class RedactionLoggerConfigurationExtensions
{
    /// <summary>
    /// Routes every event through a <see cref="RedactingSink"/> before it reaches the sinks configured in
    /// <paramref name="configureSinks"/>. Configure all real sinks inside the callback, for example
    /// <c>logger.WithSecretRedaction(registry, inner =&gt; inner.ReadFrom.Configuration(cfg).WriteTo.Console())</c>.
    /// </summary>
    public static LoggerConfiguration WithSecretRedaction(
        this LoggerConfiguration configuration,
        ISecretRegistry registry,
        Action<LoggerConfiguration> configureSinks)
    {
        var inner = new LoggerConfiguration().MinimumLevel.Verbose();
        configureSinks(inner);
        return configuration.WriteTo.Sink(new RedactingSink(registry, inner.CreateLogger()));
    }
}
