using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Rewrites the credentials a request path or query string carries, for a service whose routes or
/// query parameters take one.
/// </summary>
/// <remarks>
/// It recognises only a path starting with <c>/</c>, optionally followed by a query string, or a
/// bare query string starting with <c>?</c>, such as the hosting request line's. The
/// <see cref="LogRecordCleaner"/> and <see cref="RequestPathRedactingActivityProcessor"/> find those, and hosts,
/// inside other text, such as an exception's message
/// (see <see cref="RequestPathRedactionExtensions.TryRedactText"/>). Code that stores a path
/// anywhere else redacts it with <see cref="RequestPathRedactionExtensions.Redact"/>.
/// <para>
/// Known limit: a relative file path in prose that reads as a page path, such as <c>src/clock/readme.md</c>, is
/// redacted, as nothing tells it from an address behind a host of one word.
/// </para>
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
    /// Registers <typeparamref name="TRedactor"/>. The log and span code registered in
    /// <see cref="Extensions"/> picks it up from DI.
    /// </summary>
    public static IServiceCollection AddRequestPathRedactor<TRedactor>(this IServiceCollection services)
        where TRedactor : class, IRequestPathRedactor
    {
        services.AddSingleton<TRedactor>();
        services.AddSingleton<IRequestPathRedactor>(sp => sp.GetRequiredService<TRedactor>());
        return services;
    }

    /// <summary>Returns <paramref name="path"/> with its credentials redacted.</summary>
    public static string Redact(this IRequestPathRedactor redactor, string path) =>
        redactor.TryRedact(path, out var redacted) ? redacted : path;

    /// <summary>
    /// Returns <paramref name="text"/>, a telemetry value, with its credentials redacted. One that is a path,
    /// a query string or an absolute URL is also redacted whole, as a decoded path can hold a space.
    /// </summary>
    internal static string RedactValue(this IRequestPathRedactor redactor, string text) =>
        redactor.RedactText(IsOneTarget(text) ? redactor.RedactWhole(text) : text);

    /// <summary>Returns <paramref name="text"/> with the credentials of each address quoted in it redacted.</summary>
    internal static string RedactText(this IRequestPathRedactor redactor, string text) =>
        redactor.TryRedactText(text, out var redacted) ? redacted : text;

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
            if (value is string raw && redactor.RedactValue(raw) is var redacted && redacted != raw)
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
