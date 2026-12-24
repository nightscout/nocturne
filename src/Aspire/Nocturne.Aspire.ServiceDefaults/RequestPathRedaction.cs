using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Rewrites the credentials a request path or query string carries, for a service whose routes or
/// query parameters take one.
/// </summary>
/// <remarks>
/// It recognises only a path starting with <c>/</c>, optionally followed by a query string, or a
/// bare query string starting with <c>?</c>, such as the hosting request line's. The
/// telemetry appliers in this file also redact a host and the path of an absolute URL (see
/// <see cref="RequestPathRedactionExtensions.TryRedactValue"/>). Code that composes anything else
/// around a path, such as <c>"GET /api/..."</c>, redacts the path with
/// <see cref="RequestPathRedactionExtensions.Redact"/> before composing it.
/// </remarks>
public interface IRequestPathRedactor
{
    /// <summary>
    /// Returns false, leaving <paramref name="redacted"/> null, when <paramref name="path"/> carries
    /// no credential.
    /// </summary>
    bool TryRedact(string path, [NotNullWhen(true)] out string? redacted);

    /// <summary>
    /// Replaces a credential that is part of a host, wherever a host stands in <paramref name="text"/>.
    /// Returns false, leaving <paramref name="redacted"/> null, when there is none.
    /// </summary>
    bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted);
}

public static class RequestPathRedactionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TRedactor"/> and the log scope provider that applies it.
    /// The log and span processors registered in <see cref="Extensions"/> pick it up from DI.
    /// </summary>
    public static IServiceCollection AddRequestPathRedactor<TRedactor>(this IServiceCollection services)
        where TRedactor : class, IRequestPathRedactor
    {
        services.AddSingleton<TRedactor>();
        services.AddSingleton<IRequestPathRedactor>(sp => sp.GetRequiredService<TRedactor>());
        services.AddSingleton<IExternalScopeProvider>(sp =>
            new RequestPathRedactingScopeProvider(sp.GetRequiredService<IRequestPathRedactor>())
        );
        return services;
    }

    /// <summary>Returns <paramref name="path"/> with its credentials redacted.</summary>
    public static string Redact(this IRequestPathRedactor redactor, string path) =>
        redactor.TryRedact(path, out var redacted) ? redacted : path;

    /// <summary>
    /// Redacts a telemetry value that is a path, a query string, a host or an absolute URL, whose
    /// host, path and query are redacted in place.
    /// </summary>
    internal static bool TryRedactValue(
        this IRequestPathRedactor redactor,
        string value,
        [NotNullWhen(true)] out string? redacted
    )
    {
        if (value.StartsWith('/') || value.StartsWith('?'))
        {
            return redactor.TryRedact(value, out redacted);
        }

        var pathRedacted = redactor.TryRedactAbsolute(value, out redacted);
        if (!redactor.TryRedactHost(redacted ?? value, out var hostRedacted))
        {
            return pathRedacted;
        }

        redacted = hostRedacted;
        return true;
    }

    private static bool TryRedactAbsolute(
        this IRequestPathRedactor redactor,
        string value,
        [NotNullWhen(true)] out string? redacted
    )
    {
        redacted = null;
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        var pathStart = scheme < 0 ? -1 : value.IndexOf('/', scheme + 3);
        if (pathStart < 0)
        {
            return false;
        }

        var fragment = value.IndexOf('#', pathStart);
        var pathAndQuery = fragment < 0 ? value[pathStart..] : value[pathStart..fragment];
        if (!redactor.TryRedact(pathAndQuery, out var redactedPath))
        {
            return false;
        }

        redacted = string.Concat(value.AsSpan(0, pathStart), redactedPath, fragment < 0 ? "" : value[fragment..]);
        return true;
    }

    /// <summary>
    /// The text a log formatter renders for a string, <see cref="Uri"/> or
    /// <see cref="Microsoft.AspNetCore.Http.PathString"/> attribute, else null.
    /// </summary>
    internal static string? RedactableText(object? value) =>
        value switch
        {
            string text => text,
            Uri or Microsoft.AspNetCore.Http.PathString => value.ToString(),
            _ => null,
        };
}

/// <summary>
/// Redacts credential paths in a span's tags and display name. Registered ahead of the exporters,
/// and a processor rather than an instrumentation enrich hook so it runs after every tag is set.
/// </summary>
internal sealed class RequestPathRedactingActivityProcessor(IRequestPathRedactor? redactor) : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (redactor is null)
        {
            return;
        }

        List<(string Key, string Raw, string Redacted)>? redactedTags = null;
        foreach (var (key, value) in data.TagObjects)
        {
            if (value is string raw && redactor.TryRedactValue(raw, out var redacted))
            {
                (redactedTags ??= []).Add((key, raw, redacted));
            }
        }

        foreach (var (key, raw, redacted) in redactedTags ?? [])
        {
            data.SetTag(key, redacted);
            data.DisplayName = data.DisplayName.Replace(raw, redacted, StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Pushes a copy of each scope with its credential paths redacted, since the hosting scope captures
/// the raw path before routing has run and the logger has no later hook to rewrite it.
/// </summary>
/// <remarks>
/// Replacing the logger factory's own scope provider drops the <c>ActivityTrackingOptions</c>
/// scope; OpenTelemetry log records carry the trace and span ids themselves.
/// </remarks>
internal sealed class RequestPathRedactingScopeProvider(IRequestPathRedactor redactor) : IExternalScopeProvider
{
    private readonly LoggerExternalScopeProvider _inner = new();

    public void ForEachScope<TState>(Action<object?, TState> callback, TState state) =>
        _inner.ForEachScope(callback, state);

    public IDisposable Push(object? state)
    {
        if (RequestPathRedactingLogProcessor.AsAttributes(state) is { } values
            && RequestPathRedactingLogProcessor.TryRedact(redactor, values, out var redacted))
        {
            var text = RequestPathRedactingLogProcessor.RedactMessage(state?.ToString() ?? "", values, redacted);
            return _inner.Push(new RedactedValues(redacted, text));
        }

        return _inner.Push(state);
    }
}

/// <summary>
/// A copy of a scope's or record's values with their credential paths redacted. Its text is
/// <paramref name="text"/> when the record's formatted message is known, else the values joined.
/// </summary>
internal sealed class RedactedValues(List<KeyValuePair<string, object?>> values, string? text = null)
    : IReadOnlyList<KeyValuePair<string, object?>>
{
    public KeyValuePair<string, object?> this[int index] => values[index];

    public int Count => values.Count;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => values.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => text ?? string.Join(" ", values.Select(v => $"{v.Key}:{v.Value}"));
}

/// <summary>
/// Redacts credential paths in a record's attributes and formatted message. Registered ahead of
/// the exporters so they only ever see the redacted record.
/// </summary>
internal sealed class RequestPathRedactingLogProcessor(IRequestPathRedactor? redactor) : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        if (redactor is null
            || data.Attributes is not { } attributes
            || !TryRedact(redactor, attributes, out var redacted))
        {
            return;
        }

        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = RedactMessage(message, attributes, redacted);
        }

        data.Attributes = redacted;
    }

    /// <summary>
    /// The second half of the one rule for a log record, after <see cref="TryRedact"/> redacted its
    /// attributes: replaces in the formatted message every raw value that redaction replaced.
    /// </summary>
    internal static string RedactMessage(
        string message,
        IReadOnlyList<KeyValuePair<string, object?>> attributes,
        List<KeyValuePair<string, object?>> redactedAttributes
    )
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            if (!ReferenceEquals(attributes[i].Value, redactedAttributes[i].Value)
                && RequestPathRedactionExtensions.RedactableText(attributes[i].Value) is { } raw
                && redactedAttributes[i].Value is string replacement)
            {
                message = message.Replace(raw, replacement, StringComparison.Ordinal);
            }
        }

        return message;
    }

    /// <summary>The key-value pairs of a scope or record state, else null.</summary>
    internal static IReadOnlyList<KeyValuePair<string, object?>>? AsAttributes(object? state) =>
        state switch
        {
            IReadOnlyList<KeyValuePair<string, object?>> list => list,
            IEnumerable<KeyValuePair<string, object?>> values => [.. values],
            _ => null,
        };

    internal static bool TryRedact(
        IRequestPathRedactor redactor,
        IReadOnlyList<KeyValuePair<string, object?>> values,
        [NotNullWhen(true)] out List<KeyValuePair<string, object?>>? redacted
    )
    {
        redacted = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (RequestPathRedactionExtensions.RedactableText(values[i].Value) is { } value
                && redactor.TryRedactValue(value, out var redactedValue))
            {
                redacted ??= [.. values];
                redacted[i] = new(values[i].Key, redactedValue);
            }
        }

        return redacted is not null;
    }
}

/// <summary>
/// Redacts each record a wrapped provider writes by the rule of <see cref="RequestPathRedactingLogProcessor"/>,
/// so the console output of any formatter carries no credential path.
/// </summary>
[ProviderAlias("Console")]
internal sealed class RequestPathRedactingLoggerProvider(ILoggerProvider inner, IRequestPathRedactor? redactor)
    : ILoggerProvider, ISupportExternalScope
{
    public ILogger CreateLogger(string categoryName) =>
        redactor is null ? inner.CreateLogger(categoryName) : new RedactingLogger(inner.CreateLogger(categoryName), redactor);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
        (inner as ISupportExternalScope)?.SetScopeProvider(scopeProvider);

    // The container owns the inner provider and disposes it.
    public void Dispose()
    {
    }

    private sealed class RedactingLogger(ILogger inner, IRequestPathRedactor redactor) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            var attributes = RequestPathRedactingLogProcessor.AsAttributes(state);
            if (attributes is not null
                && RequestPathRedactingLogProcessor.TryRedact(redactor, attributes, out var redacted))
            {
                var message = RequestPathRedactingLogProcessor.RedactMessage(
                    formatter(state, exception),
                    attributes,
                    redacted
                );
                inner.Log<IReadOnlyList<KeyValuePair<string, object?>>>(
                    logLevel,
                    eventId,
                    new RedactedValues(redacted, message),
                    exception,
                    (_, _) => message
                );
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
