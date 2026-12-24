using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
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
/// telemetry appliers in this file find those, and hosts, inside other text, such as an exception's message
/// (see <see cref="RequestPathRedactionExtensions.TryRedactText"/>). Code that stores a path
/// anywhere else redacts it with <see cref="RequestPathRedactionExtensions.Redact"/>.
/// </remarks>
public interface IRequestPathRedactor
{
    /// <summary>
    /// Returns false, leaving <paramref name="redacted"/> null, when <paramref name="path"/> carries
    /// no credential. A redacted credential is written as <c>{name}</c>, which the scan of a text
    /// that was already redacted relies on.
    /// </summary>
    bool TryRedact(string path, [NotNullWhen(true)] out string? redacted);

    /// <summary>
    /// Replaces a credential that is part of a host, wherever a host stands in <paramref name="text"/>.
    /// Returns false, leaving <paramref name="redacted"/> null, when there is none.
    /// </summary>
    bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted);
}

public static partial class RequestPathRedactionExtensions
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
    /// Redacts a telemetry value. One that is a path, a query string or an absolute URL is also
    /// redacted whole, as a decoded path can hold a space. Null when it holds no credential.
    /// </summary>
    internal static object? RedactedValue(this IRequestPathRedactor redactor, object? value)
    {
        switch (value)
        {
            case string text:
                return redactor.RedactedText(IsOneTarget(text) ? redactor.RedactWhole(text) : text, text);
            case Uri or Microsoft.AspNetCore.Http.PathString or Microsoft.AspNetCore.Http.QueryString:
                var target = value.ToString() ?? "";
                return redactor.RedactedText(redactor.RedactWhole(target), target);
            case Exception:
                var shown = value.ToString() ?? "";
                return redactor.RedactedText(shown, shown);
            case ICollection or IReadOnlyCollection<object>:
                return redactor.RedactedItems((IEnumerable)value);
            default:
                return null;
        }
    }

    /// <summary>
    /// The items as the text a sink shows for them, or null when none holds a credential. A collection
    /// inside the collection is not followed, as it can hold itself.
    /// </summary>
    private static string?[]? RedactedItems(this IRequestPathRedactor redactor, IEnumerable items)
    {
        var any = false;
        var shown = new List<object?>();
        foreach (var item in items)
        {
            var redacted = item is IEnumerable and not string ? null : redactor.RedactedValue(item);
            any |= redacted is not null;
            shown.Add(redacted ?? item);
        }

        return any ? [.. shown.Select(item => item is null ? null : Convert.ToString(item, CultureInfo.InvariantCulture))] : null;
    }

    private static string? RedactedText(this IRequestPathRedactor redactor, string text, string original)
    {
        var redacted = redactor.TryRedactText(text, out var scanned) ? scanned : text;
        return redacted == original ? null : redacted;
    }

    /// <summary>
    /// Whether the text can be one path, query string or URL. Only a decoded path can hold a space, so
    /// a space elsewhere means prose, whose words after the target must stay.
    /// </summary>
    private static bool IsOneTarget(string text)
    {
        var decodedPath = text.StartsWith('/') || text.StartsWith('?');
        var query = decodedPath ? text.IndexOf('?') : 0;
        return query < 0 || !text.AsSpan(query).ContainsAny(" \t\r\n");
    }

    private static string RedactWhole(this IRequestPathRedactor redactor, string value)
    {
        if (value.StartsWith('/') || value.StartsWith('?'))
        {
            return redactor.Redact(value);
        }

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        var pathStart = scheme < 0 ? -1 : value.IndexOfAny(['/', '?'], scheme + 3);
        if (pathStart < 0)
        {
            return value;
        }

        var fragment = value.IndexOf('#', pathStart);
        var pathAndQuery = fragment < 0 ? value[pathStart..] : value[pathStart..fragment];
        return string.Concat(
            value.AsSpan(0, pathStart),
            redactor.Redact(pathAndQuery),
            fragment < 0 ? "" : value.AsSpan(fragment)
        );
    }

    /// <summary>Redacts every path, query string, host and absolute URL quoted in <paramref name="text"/>.</summary>
    internal static bool TryRedactText(
        this IRequestPathRedactor redactor,
        string text,
        [NotNullWhen(true)] out string? redacted
    )
    {
        redacted = QuotedTarget().Replace(text, match =>
        {
            var target = match.Groups["target"].Value;
            var path = target.TrimEnd('.', ',', ';', ':', ')');
            return redactor.TryRedact(path, out var redactedPath)
                ? string.Concat(
                    match.Value.AsSpan(0, match.Length - target.Length),
                    redactedPath,
                    target.AsSpan(path.Length)
                )
                : match.Value;
        });
        if (redactor.TryRedactHost(redacted, out var hostRedacted))
        {
            redacted = hostRedacted;
        }

        if (redacted != text)
        {
            return true;
        }

        redacted = null;
        return false;
    }

    /// <summary>
    /// A path, a query string or both, after the authority when it is part of a URL. The path ends at
    /// the first character that no route or token holds. The query goes on to a space or a closing
    /// quote; a quote inside a value (<c>?find='x'&amp;token=...</c>) does not close it.
    /// </summary>
    [GeneratedRegex($"(?:://[^\\s/?#\"'`<>]*)?(?<target>{PathPattern}(?:{QueryPattern})?|{QueryPattern})")]
    private static partial Regex QuotedTarget();

    private const string PathPattern = """/(?:[\w\-.~%+=@$&*/]|\{\w+\})*""";

    private const string QueryPattern =
        """\?(?:[^\s"'`<>]|["'`](?![.,;:(){}[\]\\]*(?:\s|\z)|[.,;:(){}[\]\\]+["'`]))*""";

    /// <summary>
    /// The text a log formatter renders for an attribute that can hold a path, else null.
    /// </summary>
    internal static string? RedactableText(object? value) =>
        value switch
        {
            string text => text,
            Uri
                or Exception
                or Microsoft.AspNetCore.Http.PathString
                or Microsoft.AspNetCore.Http.QueryString => value.ToString(),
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

        List<(string Key, object? Raw, object Redacted)>? redactedTags = null;
        foreach (var (key, value) in data.TagObjects)
        {
            if (redactor.RedactedValue(value) is { } redacted)
            {
                (redactedTags ??= []).Add((key, value, redacted));
            }
        }

        foreach (var (key, raw, redacted) in redactedTags ?? [])
        {
            data.SetTag(key, redacted);
            if (raw is string rawText && redacted is string redactedText)
            {
                data.DisplayName = data.DisplayName.Replace(rawText, redactedText, StringComparison.Ordinal);
            }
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
            var text = RequestPathRedactingLogProcessor.RedactMessage(redactor, state?.ToString() ?? "", values, redacted);
            return _inner.Push(new RedactedValues(redacted, text));
        }

        return _inner.Push(redactor.RedactedValue(state) ?? state);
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
/// Stands in for an exception whose text quotes a credential path: the original's text, with its
/// type, inner exceptions and stack frames, redacted. It keeps no reference to the original, so a
/// sink cannot reach the raw message through it.
/// </summary>
internal sealed class RedactedException : Exception
{
    private readonly string _text;

    private RedactedException(string typeName, string message, string text)
        : base(message)
    {
        TypeName = typeName;
        _text = text;
    }

    public string TypeName { get; }

    public override string ToString() => _text;

    /// <summary>Null when <paramref name="exception"/> is null or quotes no credential path.</summary>
    public static RedactedException? From(IRequestPathRedactor redactor, Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        var text = exception.ToString();
        var textChanged = redactor.TryRedactText(text, out var redactedText);
        var messageChanged = redactor.TryRedactText(exception.Message, out var redactedMessage);
        return textChanged || messageChanged
            ? new RedactedException(
                exception.GetType().Name,
                redactedMessage ?? exception.Message,
                redactedText ?? text
            )
            : null;
    }
}

/// <summary>
/// Redacts credential paths in a record's attributes, body, formatted message and exception. Registered
/// ahead of the exporters so they only ever see the redacted record.
/// </summary>
internal sealed class RequestPathRedactingLogProcessor(IRequestPathRedactor? redactor) : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        if (redactor is null)
        {
            return;
        }

        List<KeyValuePair<string, object?>>? redacted = null;
        if (data.Attributes is { } attributes)
        {
            TryRedact(redactor, attributes, out redacted);
        }

        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = RedactMessage(redactor, message, data.Attributes, redacted);
        }

        if (data.Body is { } body && redactor.TryRedactText(body, out var redactedBody))
        {
            data.Body = redactedBody;
        }

        var exception = RedactedException.From(redactor, data.Exception);
        if (exception is not null)
        {
            // The OTLP exporter names the CLR type of LogRecord.Exception, which would be the
            // stand-in's, so the record carries the attributes that exporter would have written.
            redacted ??= [.. data.Attributes ?? []];
            redacted.Add(new("exception.type", exception.TypeName));
            redacted.Add(new("exception.message", exception.Message));
            redacted.Add(new("exception.stacktrace", exception.ToString()));
            data.Exception = null;
        }

        if (redacted is not null)
        {
            data.Attributes = redacted;
        }
    }

    /// <summary>
    /// The second half of the one rule for a log record, after <see cref="TryRedact"/> redacted its
    /// attributes: replaces in the formatted message every raw value that redaction replaced, and
    /// every credential path the formatter composed itself.
    /// </summary>
    internal static string RedactMessage(
        IRequestPathRedactor redactor,
        string message,
        IReadOnlyList<KeyValuePair<string, object?>>? attributes,
        List<KeyValuePair<string, object?>>? redactedAttributes
    )
    {
        for (var i = 0; i < (redactedAttributes is null ? 0 : attributes?.Count ?? 0); i++)
        {
            if (!ReferenceEquals(attributes![i].Value, redactedAttributes![i].Value)
                && RequestPathRedactionExtensions.RedactableText(attributes[i].Value) is { } raw
                && redactedAttributes[i].Value is string replacement)
            {
                message = message.Replace(raw, replacement, StringComparison.Ordinal);
            }
        }

        return redactor.TryRedactText(message, out var redacted) ? redacted : message;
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
            if (redactor.RedactedValue(values[i].Value) is { } redactedValue)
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
            List<KeyValuePair<string, object?>>? redacted = null;
            if (attributes is not null)
            {
                RequestPathRedactingLogProcessor.TryRedact(redactor, attributes, out redacted);
            }

            // A formatter can return null despite its signature, and the console logger accepts that.
            string? original = formatter(state, exception);
            var message = original is null
                ? null
                : RequestPathRedactingLogProcessor.RedactMessage(redactor, original, attributes, redacted);
            var redactedException = RedactedException.From(redactor, exception);
            if (redacted is null && redactedException is null && message == original)
            {
                inner.Log(logLevel, eventId, state, exception, (_, _) => original!);
                return;
            }

            inner.Log<IReadOnlyList<KeyValuePair<string, object?>>>(
                logLevel,
                eventId,
                new RedactedValues(redacted ?? [.. attributes ?? []], message),
                redactedException ?? exception,
                (_, _) => message!
            );
        }
    }
}
