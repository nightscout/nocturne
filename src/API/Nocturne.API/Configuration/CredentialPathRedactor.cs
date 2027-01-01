using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Nocturne.API.Attributes;
using Nocturne.API.Multitenancy;

namespace Nocturne.API.Configuration;

/// <summary>
/// Replaces each <see cref="CredentialRouteValueAttribute"/> segment of a request path with its
/// route parameter name, e.g. <c>/api/v2/authorization/request/{accessToken}</c>, the value of each of
/// <see cref="CredentialQueryParameters"/> with the parameter name, and the credentials inside each of
/// <see cref="ReturnAddressParameters"/>. In a host it replaces the token of a public share.
/// </summary>
/// <remarks>
/// Paths are matched against the routes themselves rather than the matched endpoint, because the
/// hosting log scope and request lines capture the path before routing runs. A path below a
/// credential is redacted whether or not a route answers it. A parameter segment
/// matches any value and constraints are ignored, so a path that also fits another route, such as
/// <c>DELETE api/v4/alert-invites/{id:guid}</c> or <c>member-invites/{inviteId:guid}</c>, is redacted too. The routes are read in
/// <see cref="Load"/>, once every endpoint is mapped.
/// </remarks>
public sealed partial class CredentialPathRedactor : IRequestPathRedactor
{
    /// <summary>
    /// The parameters a caller authenticates with (<c>?token=</c>, <c>?secret=</c> and, on SignalR,
    /// <c>?access_token=</c>), and the ones that finish a sign-in, a device sign-in or a chat link. Also the id
    /// of a chat account, which is the phone number on WhatsApp.
    /// </summary>
    public static readonly IReadOnlyList<string> CredentialQueryParameters =
        ["token", "secret", "access_token", "code", "user_code", "claim", "state", "platformUserId"];

    /// <summary>
    /// The parameters that hold the address of a page to return to, which can itself hold a credential.
    /// </summary>
    public static readonly IReadOnlyList<string> ReturnAddressParameters = ["returnUrl", "redirect", "next"];

    /// <summary>
    /// How deep return addresses are followed into each other. A deeper one is replaced whole: each
    /// level encodes the ones inside it again, so an unlimited depth lets one long query cost seconds.
    /// </summary>
    private const int MaxAddressDepth = 4;

    private volatile IReadOnlyList<CredentialRoute> _apiRoutes = [];

    public void Load(IEnumerable<Endpoint> endpoints)
    {
        _apiRoutes =
        [
            .. CredentialRoute.From(endpoints
                    .OfType<RouteEndpoint>()
                    .Select(endpoint => (
                        endpoint.RoutePattern,
                        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo)))
                // A path below two of them holds the credentials of the longer one.
                .OrderByDescending(route => route.PrefixLength),
        ];
    }

    public bool TryRedactHost(string text, [NotNullWhen(true)] out string? redacted)
    {
        redacted = text.Contains(ShareLabel, StringComparison.OrdinalIgnoreCase) && ShareToken().IsMatch(text)
            ? ShareToken().Replace(text, "{token}")
            : null;
        return redacted is not null;
    }

    public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
    {
        redacted = path.StartsWith('/') || path.StartsWith('?') ? RedactTarget(path, 0) : null;
        return redacted is not null;
    }

    private string? RedactTarget(string path, int depth)
    {
        var queryStart = path.IndexOf('?');
        var pathPart = queryStart < 0 ? path : path[..queryStart];
        var query = queryStart < 0 ? "" : path[queryStart..];

        var redactedPath = RedactRoute(pathPart);
        var redactedQuery = RedactQuery(query, depth);
        return redactedPath is null && redactedQuery is null
            ? null
            : (redactedPath ?? pathPart) + (redactedQuery ?? query);
    }

    /// <summary>
    /// The segments a route is matched against: a doubled, leading or trailing slash adds none, as
    /// the server's own resolution drops empty segments, and an escaped literal is the literal.
    /// </summary>
    private static string[] Segments(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.UnescapeDataString(segments[i]);
        }

        return segments;
    }

    private string? RedactRoute(string path)
    {
        var segments = Segments(path);
        return _apiRoutes.Concat(CredentialPages.Routes)
            .FirstOrDefault(route => route.HoldsCredential(segments))
            ?.Redact(path.Split('/'));
    }

    /// <summary>
    /// Names match after URL decoding, and the whole query is scanned because a server-side query
    /// has no fragment. A query found in a log text can run on into the text after it, such as the next
    /// items of a JSON list, so a pair that holds no credential of its own is searched for a further
    /// query and for paths.
    /// </summary>
    private string? RedactQuery(string query, int depth)
    {
        if (query.Length == 0)
        {
            return null;
        }

        StringBuilder? builder = null;
        var copied = 0;
        var position = 1;
        var separator = PairSeparator().Match(query, position);
        while (position <= query.Length)
        {
            if (separator.Success && separator.Index < position)
            {
                separator = PairSeparator().Match(query, position);
            }

            var pairEnd = separator.Success ? separator.Index : query.Length;
            var pair = query.AsSpan(position, pairEnd - position);
            var next = separator.Success ? pairEnd + separator.Length : query.Length + 1;
            var start = position;
            string? replacement = null;
            var examined = false;
            var equals = pair.IndexOfAny('=', '?');
            if (equals >= 0 && pair[equals] == '=' && pair.Length > equals + 1)
            {
                start = position + equals + 1;
                examined = TryRedactValue(pair[..equals], pair[(equals + 1)..], depth, out replacement, out var length);
                if (examined && start + length < pairEnd)
                {
                    pairEnd = next = start + length;
                }
            }

            if (!examined)
            {
                start = position;
                if (pair.IndexOf('?') is var inner and >= 0)
                {
                    pairEnd = position + inner;
                    next = pairEnd + 1;
                    pair = pair[..inner];
                }

                replacement = RedactPathsIn(pair);
            }

            if (replacement is not null)
            {
                builder ??= new StringBuilder(query.Length);
                builder.Append(query, copied, start - copied).Append(replacement);
                copied = pairEnd;
            }

            position = next;
        }

        return builder?.Append(query, copied, query.Length - copied).ToString();
    }

    private string? RedactPathsIn(ReadOnlySpan<char> pair)
    {
        if (!pair.Contains('/'))
        {
            return null;
        }

        var text = pair.ToString();
        var redacted = PathInText().Replace(text, match =>
        {
            var path = match.Groups["path"];
            return RedactRoute(path.Value) is { } route ? match.Value[..(path.Index - match.Index)] + route : match.Value;
        });
        return redacted == text ? null : redacted;
    }

    /// <summary>
    /// Whether the name is that of a credential or a return address. Such a value is examined once, whole,
    /// also when <paramref name="replacement"/> is null because it holds no credential: reading it again
    /// from each query inside it would cost the square of its length at every level of encoding.
    /// </summary>
    /// <remarks>
    /// <paramref name="length"/> is how much of <paramref name="value"/> was examined. An address holds no
    /// quote, so it ends at one; a secret can hold one.
    /// </remarks>
    private bool TryRedactValue(
        ReadOnlySpan<char> encodedName,
        ReadOnlySpan<char> value,
        int depth,
        out string? replacement,
        out int length)
    {
        length = value.Length;
        if (NameIn(CredentialQueryParameters, encodedName) is { } credential)
        {
            replacement = $"{{{credential}}}";
            return true;
        }

        if (NameIn(ReturnAddressParameters, encodedName) is not { } returnAddress)
        {
            replacement = null;
            return false;
        }

        foreach (var quote in Quote().EnumerateMatches(value))
        {
            length = quote.Index;
            value = value[..length];
            break;
        }

        replacement = depth == MaxAddressDepth
            ? $"{{{returnAddress}}}"
            : RedactAddress(Unescape(value), depth + 1) is { } redacted ? Uri.EscapeDataString(redacted) : RedactPathsIn(value);
        return true;
    }

    /// <summary>A path or an absolute URL, with its credentials replaced; null when it holds none.</summary>
    private string? RedactAddress(string address, int depth)
    {
        var origin = Origin().Match(address).Length;
        var redacted = RedactTarget(address[origin..], depth) is { } target ? address[..origin] + target : null;
        return TryRedactHost(redacted ?? address, out var hostRedacted) ? hostRedacted : redacted;
    }

    private static string Unescape(ReadOnlySpan<char> encoded) =>
        encoded.IndexOfAny('%', '+') < 0
            ? encoded.ToString()
            : Uri.UnescapeDataString(encoded.ToString().Replace('+', ' '));

    private static string? NameIn(IReadOnlyList<string> parameters, ReadOnlySpan<char> encodedName)
    {
        var name = Unescape(encodedName);
        return parameters.FirstOrDefault(parameter => name.Equals(parameter, StringComparison.OrdinalIgnoreCase));
    }

    private const string ShareLabel = "." + SubdomainParser.ShareSubdomainLabel + ".";

    /// <summary>
    /// The label before <see cref="ShareLabel"/>, anywhere a host can stand. A match starts only where a
    /// label does, after an escape such as <c>%2F</c> too, so a long text costs one pass.
    /// </summary>
    [GeneratedRegex(@"(?:(?<![\w%-])|(?<=%[0-9a-f]{2}))[\w-]+(?=\." + SubdomainParser.ShareSubdomainLabel + @"\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShareToken();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://[^/?#]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Origin();

    /// <summary>An <c>&amp;</c>, also as HTML and as System.Text.Json escape it.</summary>
    [GeneratedRegex(@"&(?:amp;)?|\\u0026")]
    private static partial Regex PairSeparator();

    [GeneratedRegex(@"""|\\u0022")]
    private static partial Regex Quote();

    /// <summary>A path up to the first character that no route or token holds, after the host when a URL has one.</summary>
    [GeneratedRegex("""(?:://[^\s/"'`<>]*)?(?<path>/[\w\-.~%+=@$*/{}]*)""")]
    private static partial Regex PathInText();
}
