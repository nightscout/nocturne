using System.Collections;
using System.Text;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Makes each log record safe to read as a line, whoever wrote the text in it: a control, format or
/// line-separator character becomes a space (<see cref="FoldedText"/>), a long text is cut, and the
/// credentials that the service's <see cref="IRequestPathRedactor"/> knows are redacted. A host that calls
/// <see cref="Extensions.AddServiceDefaults"/> writes only records that passed here, so its log calls pass their
/// values as they are. A new sink goes behind <see cref="CleaningLoggerProvider"/> or, in OpenTelemetry, after
/// <see cref="CleaningLogProcessor"/>.
/// </summary>
/// <remarks>
/// Credentials go first: a credential with a control character in it would be two words after the folding,
/// and only the first would be redacted.
/// </remarks>
internal sealed class LogRecordCleaner(IRequestPathRedactor? redactor)
{
    /// <summary>Bounds what a caller can make one value of a record hold. Long enough for most SQL commands.</summary>
    private const int MaxValueLength = 4000;

    private const int MaxMessageLength = 4 * MaxValueLength;

    private const int MaxExceptionLength = 16 * MaxValueLength;

    /// <summary>
    /// A copy of <paramref name="values"/> with every unclean one replaced by its clean text, or null when all
    /// are clean.
    /// </summary>
    public List<KeyValuePair<string, object?>>? CleanValues(IReadOnlyList<KeyValuePair<string, object?>> values)
    {
        List<KeyValuePair<string, object?>>? cleaned = null;
        for (var i = 0; i < values.Count; i++)
        {
            var (key, value) = values[i];
            var name = FoldedText.Fold(key);
            var replacement = CleanValue(value);
            if (replacement is not null || name != key)
            {
                cleaned ??= [.. values];
                cleaned[i] = new(name, replacement ?? value);
            }
        }

        return cleaned;
    }

    /// <summary>The clean form of a value, or null when it is clean.</summary>
    public object? CleanValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return Changed(text, CleanText(text));
            case Exception exception:
                return CleanException(exception)?.ToString();
            case var _ when IsNoText(value):
                return null;
            case ICollection or IReadOnlyCollection<object>:
                return CleanItems((IEnumerable)value);
        }

        var shown = value.ToString() ?? "";
        return Changed(shown, CleanText(shown));
    }

    /// <summary>
    /// The one line of a record: the raw text of each value in <paramref name="values"/> that
    /// <paramref name="cleaned"/> replaced is replaced, then what the formatter composed itself is cleaned.
    /// </summary>
    public string CleanMessage(
        string message,
        IReadOnlyList<KeyValuePair<string, object?>>? values,
        List<KeyValuePair<string, object?>>? cleaned
    )
    {
        if (cleaned is not null && values is not null)
        {
            // The longest first: a short one, such as a line break alone, can be a part of another.
            var replaced = values
                .Zip(cleaned, (value, clean) => (Raw: value.Value, Clean: clean.Value as string))
                .Where(pair => pair.Clean is not null && !ReferenceEquals(pair.Raw, pair.Clean))
                .Select(pair => (Raw: pair.Raw?.ToString() ?? "", Clean: pair.Clean!))
                .Where(pair => pair.Raw.Length > 0)
                .OrderByDescending(pair => pair.Raw.Length);
            foreach (var (raw, clean) in replaced)
            {
                message = message.Replace(raw, clean, StringComparison.Ordinal);
            }
        }

        return CleanLine(message);
    }

    /// <summary>A text of several values as one line.</summary>
    public string CleanLine(string text) => FoldedText.Fold(Redacted(text, MaxMessageLength));

    /// <summary>Null when <paramref name="exception"/> is null or its text is clean.</summary>
    public CleanedException? CleanException(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        var text = exception.ToString();
        Exception[] chain = [.. Chain(exception)];
        var cleanedText = text;
        foreach (var message in chain.Select(one => one.Message ?? "").Distinct().OrderByDescending(message => message.Length))
        {
            if (CleanText(message) is var cleanedMessage && cleanedMessage != message)
            {
                cleanedText = cleanedText.Replace($": {message}", $": {cleanedMessage}", StringComparison.Ordinal);
            }
        }

        cleanedText = FoldLines(Redacted(cleanedText, MaxExceptionLength), chain);
        var ownMessage = CleanText(exception.Message ?? "");
        return cleanedText == text && ownMessage == exception.Message
            ? null
            : new CleanedException(exception.GetType().Name, ownMessage, cleanedText);
    }

    /// <summary>The key-value pairs of a scope or record state, else null.</summary>
    public static IReadOnlyList<KeyValuePair<string, object?>>? AsValues(object? state) =>
        state switch
        {
            IReadOnlyList<KeyValuePair<string, object?>> list => list,
            IEnumerable<KeyValuePair<string, object?>> values => [.. values],
            _ => null,
        };

    private string CleanText(string text) => FoldedText.Fold(Redacted(text, MaxValueLength, isValue: true));

    /// <summary>
    /// <paramref name="text"/> redacted and cut to <paramref name="length"/>. The redactor reads no more than
    /// twice of that, since its cost grows with the text and a caller sets the length. A host at the end of
    /// that part can have lost the label that tells its token, so an end that shows is taken off.
    /// </summary>
    private string Redacted(string text, int length, bool isValue = false)
    {
        var read = ColumnText.Fit(text, 2 * length);
        var redacted = redactor is null ? read : isValue ? redactor.RedactValue(read) : redactor.RedactText(read);
        if (redacted.Length > length)
        {
            return ColumnText.Fit(redacted, length) + "...";
        }

        return read.Length < text.Length ? redacted.TrimEnd(HostCharacters) + "..." : redacted;
    }

    private static readonly char[] HostCharacters =
        [.. "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz-.%"];

    private static string? Changed(string raw, string cleaned) => cleaned == raw ? null : cleaned;

    private string?[]? CleanItems(IEnumerable items)
    {
        var changed = false;
        var cleaned = new List<string?>();
        foreach (var item in items)
        {
            var raw = item?.ToString();
            var text = raw is null || IsNoText(item) ? raw : CleanText(raw);
            changed |= text != raw;
            cleaned.Add(text);
        }

        return changed ? [.. cleaned] : null;
    }

    /// <summary>A number, a date, an id, a name of an enum.</summary>
    private static bool IsNoText(object? value) =>
        value is IConvertible and not (string or char) || value is ISpanFormattable and not (Uri or char);

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        IEnumerable<Exception> inner = exception switch
        {
            AggregateException many => many.InnerExceptions,
            { InnerException: { } one } => [one],
            _ => [],
        };
        return inner.SelectMany(Chain).Prepend(exception);
    }

    /// <summary>
    /// The text of an exception with each line folded. A line that is no stack frame of one in
    /// <paramref name="chain"/>, and no heading of one, is text that the type adds to its own, such as the
    /// details of a database error. It gets a mark, so it does not read as a frame or as another record. Only a
    /// line that names a type of the chain as an inner exception passes without one.
    /// </summary>
    private string FoldLines(string text, Exception[] chain)
    {
        if (!text.Contains('\n'))
        {
            return FoldedText.Fold(text);
        }

        var frames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trace in chain.Select(one => one.StackTrace).OfType<string>())
        {
            foreach (var frame in Redacted(trace, MaxExceptionLength).AsSpan().EnumerateLines())
            {
                frames.Add(frame.ToString());
            }
        }

        var builder = new StringBuilder(text.Length);
        var first = true;
        foreach (var span in text.AsSpan().EnumerateLines())
        {
            var line = span.ToString();
            if (!first)
            {
                builder.Append(Environment.NewLine).Append(IsOwnLine(line) ? "" : "   | ");
            }

            builder.Append(FoldedText.Fold(line));
            first = false;
        }

        return builder.ToString();

        bool IsOwnLine(string line) =>
            line.Length == 0
            || line == EndOfInner
            || frames.Contains(line.EndsWith(EndOfAggregated, StringComparison.Ordinal) ? line[..^EndOfAggregated.Length] : line)
            || line.StartsWith(" ---> ", StringComparison.Ordinal)
                && chain.Any(one => line.Contains(one.GetType().ToString(), StringComparison.Ordinal));
    }

    private const string EndOfInner = "   --- End of inner exception stack trace ---";

    private const string EndOfAggregated = "<---";
}

/// <summary>A cleaned copy of a scope's or a record's values, whose text is the cleaned text of the original.</summary>
internal sealed class CleanedValues(List<KeyValuePair<string, object?>> values, string? text)
    : IReadOnlyList<KeyValuePair<string, object?>>
{
    public KeyValuePair<string, object?> this[int index] => values[index];

    public int Count => values.Count;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => values.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => text ?? "";
}

/// <summary>
/// Stands in for an exception whose text was not clean: the original's text, with its type, inner
/// exceptions and stack frames, cleaned. It keeps no reference to the original, so a sink cannot reach the
/// raw message through it.
/// </summary>
internal sealed class CleanedException(string typeName, string message, string text) : Exception(message)
{
    public string TypeName { get; } = typeName;

    public override string ToString() => text;
}

/// <summary>
/// Pushes a cleaned copy of each scope, since the hosting scope captures the raw path before routing has run
/// and the logger has no later hook to rewrite it.
/// </summary>
/// <remarks>
/// Replacing the logger factory's own scope provider drops the <c>ActivityTrackingOptions</c>
/// scope; OpenTelemetry log records carry the trace and span ids themselves.
/// </remarks>
internal sealed class CleaningScopeProvider(LogRecordCleaner cleaner) : IExternalScopeProvider
{
    private readonly LoggerExternalScopeProvider _inner = new();

    public void ForEachScope<TState>(Action<object?, TState> callback, TState state) =>
        _inner.ForEachScope(callback, state);

    public IDisposable Push(object? state)
    {
        if (LogRecordCleaner.AsValues(state) is not { } values)
        {
            return _inner.Push(cleaner.CleanValue(state) ?? state);
        }

        return _inner.Push(cleaner.CleanValues(values) is { } cleaned
            ? new CleanedValues(cleaned, cleaner.CleanMessage(state?.ToString() ?? "", values, cleaned))
            : state);
    }
}

/// <summary>
/// Cleans a record's attributes, body, formatted message and exception. Registered ahead of the exporters so
/// they only ever see the cleaned record.
/// </summary>
internal sealed class CleaningLogProcessor(LogRecordCleaner cleaner) : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        var cleaned = data.Attributes is { } attributes ? cleaner.CleanValues(attributes) : null;
        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = cleaner.CleanMessage(message, data.Attributes, cleaned);
        }

        if (data.Body is { } body)
        {
            data.Body = cleaner.CleanLine(body);
        }

        if (cleaner.CleanException(data.Exception) is { } exception)
        {
            // The OTLP exporter names the CLR type of LogRecord.Exception, which would be the
            // stand-in's, so the record carries the attributes that exporter would have written.
            cleaned ??= [.. data.Attributes ?? []];
            cleaned.Add(new("exception.type", exception.TypeName));
            cleaned.Add(new("exception.message", exception.Message));
            cleaned.Add(new("exception.stacktrace", exception.ToString()));
            data.Exception = null;
        }

        if (cleaned is not null)
        {
            data.Attributes = cleaned;
        }
    }
}

/// <summary>
/// Cleans each record a wrapped provider writes by the rule of <see cref="LogRecordCleaner"/>, before any
/// formatter, simple or JSON, sees it.
/// </summary>
[ProviderAlias("Console")]
internal sealed class CleaningLoggerProvider(ILoggerProvider inner, LogRecordCleaner cleaner)
    : ILoggerProvider, ISupportExternalScope
{
    public ILogger CreateLogger(string categoryName) => new CleaningLogger(inner.CreateLogger(categoryName), cleaner);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
        (inner as ISupportExternalScope)?.SetScopeProvider(scopeProvider);

    // The container owns the inner provider and disposes it.
    public void Dispose()
    {
    }

    private sealed class CleaningLogger(ILogger inner, LogRecordCleaner cleaner) : ILogger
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

            var values = LogRecordCleaner.AsValues(state);
            var cleaned = values is null ? null : cleaner.CleanValues(values);

            // A formatter can return null despite its signature, and the console logger accepts that.
            string? original = formatter(state, exception);
            var message = original is null ? null : cleaner.CleanMessage(original, values, cleaned);
            var cleanedException = cleaner.CleanException(exception);
            if (cleaned is null && cleanedException is null && message == original)
            {
                inner.Log(logLevel, eventId, state, exception, (_, _) => original!);
                return;
            }

            inner.Log<IReadOnlyList<KeyValuePair<string, object?>>>(
                logLevel,
                eventId,
                new CleanedValues(cleaned ?? [.. values ?? []], message),
                cleanedException ?? exception,
                (_, _) => message!
            );
        }
    }
}
