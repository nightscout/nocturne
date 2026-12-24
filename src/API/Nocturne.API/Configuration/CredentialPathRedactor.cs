using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing.Patterns;
using Nocturne.API.Attributes;

namespace Nocturne.API.Configuration;

/// <summary>
/// Replaces each <see cref="CredentialRouteValueAttribute"/> segment of a request path with its
/// route parameter name, e.g. <c>/api/v2/authorization/request/{accessToken}</c>, and the value of
/// a <c>token</c>, <c>secret</c> or <c>access_token</c> query parameter with the parameter name, as
/// clients authenticate with <c>?token=</c>, <c>?secret=</c> and, on SignalR, <c>?access_token=</c>.
/// The <c>code</c>, <c>state</c> and <c>user_code</c> of a sign-in are redacted the same way.
/// </summary>
/// <remarks>
/// Paths are matched against the routes themselves rather than the matched endpoint, because the
/// hosting log scope and request lines capture the path before routing runs. A parameter segment
/// matches any value and constraints are ignored, so a path that also fits another route, such as
/// <c>DELETE api/v4/alert-invites/{id:guid}</c>, is redacted too. The routes are read in
/// <see cref="Load"/>, once every endpoint is mapped.
/// </remarks>
public sealed class CredentialPathRedactor : IRequestPathRedactor
{
    private static readonly string[] CredentialQueryParameters = ["token", "secret", "access_token"];

    /// <summary>
    /// Apart from <see cref="CredentialQueryParameters"/>, because <see cref="WithoutCredentialQuery"/>
    /// must still forward them: they do not authenticate the caller to Nocturne.
    /// </summary>
    private static readonly string[] RedactedQueryParameters =
        [.. CredentialQueryParameters, "code", "state", "user_code"];

    private static readonly Uri ResolutionBase = new("http://localhost/");

    private volatile CredentialRoute[] _routes = [];

    public void Load(IEnumerable<Endpoint> endpoints)
    {
        _routes = endpoints
            .OfType<RouteEndpoint>()
            .Select(CredentialRoute.From)
            .OfType<CredentialRoute>()
            .ToArray();
    }

    public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
    {
        redacted = null;
        if (!path.StartsWith('/') && !path.StartsWith('?'))
        {
            return false;
        }

        var queryStart = path.IndexOf('?');
        var pathPart = queryStart < 0 ? path : path[..queryStart];
        var query = queryStart < 0 ? "" : path[queryStart..];

        var redactedPath = RedactRoute(pathPart);
        var redactedQuery = RedactQuery(query);
        if (redactedPath is null && redactedQuery is null)
        {
            return false;
        }

        redacted = (redactedPath ?? pathPart) + (redactedQuery ?? query);
        return true;
    }

    /// <summary>
    /// <paramref name="pathAndQuery"/> without the query parameters that carry the caller's own
    /// credential, so it can be sent to a host that is not Nocturne. Other parameters keep their
    /// order and encoding.
    /// </summary>
    public static string WithoutCredentialQuery(string pathAndQuery)
    {
        var queryStart = pathAndQuery.IndexOf('?');
        if (queryStart < 0)
        {
            return pathAndQuery;
        }

        var kept = pathAndQuery[(queryStart + 1)..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair => MatchingName(pair.AsSpan(0, NameLength(pair)), CredentialQueryParameters) is null)
            .ToArray();

        return kept.Length == 0
            ? pathAndQuery[..queryStart]
            : string.Concat(pathAndQuery.AsSpan(0, queryStart + 1), string.Join('&', kept));
    }

    private static int NameLength(string pair)
    {
        var equals = pair.IndexOf('=');
        return equals < 0 ? pair.Length : equals;
    }

    /// <summary>
    /// Whether <paramref name="pathAndQuery"/>, resolved as <see cref="Uri"/> resolves a relative
    /// path (dot segments, backslashes and escapes) and with empty segments dropped, names a route
    /// with a <see cref="CredentialRouteValueAttribute"/> segment. Nocturne minted that credential,
    /// so no other host has a use for it and the request is never sent to one. A path that does not
    /// resolve counts as one, as its target host may resolve it differently.
    /// </summary>
    public bool CarriesCredentialRoute(string pathAndQuery) =>
        !Uri.TryCreate(ResolutionBase, pathAndQuery.TrimStart('/'), out var resolved)
        || MatchingRoute(Segments(resolved.AbsolutePath)) is not null;

    /// <summary>
    /// The segments a route is matched against: a doubled, leading or trailing slash adds none, as
    /// the server's own resolution drops empty segments.
    /// </summary>
    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private string? RedactRoute(string path)
    {
        if (MatchingRoute(Segments(path)) is not { } route)
        {
            return null;
        }

        return route.Redact(path.Split('/'));
    }

    private CredentialRoute? MatchingRoute(string[] segments)
    {
        var routes = _routes;
        if (routes.Length == 0 || segments.Length == 0)
        {
            return null;
        }

        foreach (var route in routes)
        {
            if (route.Matches(segments))
            {
                return route;
            }
        }

        return null;
    }

    /// <summary>
    /// Names match after URL decoding, and the whole query is scanned because a server-side query
    /// has no fragment.
    /// </summary>
    private static string? RedactQuery(string query)
    {
        if (query.Length == 0)
        {
            return null;
        }

        StringBuilder? builder = null;
        var copied = 0;
        var position = 1;
        while (position <= query.Length)
        {
            var next = query.IndexOf('&', position);
            var pairEnd = next < 0 ? query.Length : next;
            var pair = query.AsSpan(position, pairEnd - position);
            var equals = pair.IndexOf('=');
            if (equals >= 0
                && pair.Length > equals + 1
                && MatchingName(pair[..equals], RedactedQueryParameters) is { } name)
            {
                var valueStart = position + equals + 1;
                builder ??= new StringBuilder(query.Length);
                builder.Append(query, copied, valueStart - copied).Append('{').Append(name).Append('}');
                copied = pairEnd;
            }

            if (next < 0)
            {
                break;
            }

            position = next + 1;
        }

        return builder?.Append(query, copied, query.Length - copied).ToString();
    }

    private static string? MatchingName(ReadOnlySpan<char> encodedName, string[] parameters)
    {
        var name = encodedName.IndexOfAny('%', '+') < 0
            ? encodedName.ToString()
            : Uri.UnescapeDataString(encodedName.ToString().Replace('+', ' '));
        foreach (var parameter in parameters)
        {
            if (name.Equals(parameter, StringComparison.OrdinalIgnoreCase))
            {
                return parameter;
            }
        }

        return null;
    }

    /// <param name="Segments">A literal, or null for a parameter.</param>
    /// <param name="CredentialNames">The parameter name at each credential segment, else null.</param>
    private sealed record CredentialRoute(string?[] Segments, string?[] CredentialNames)
    {
        public static CredentialRoute? From(RouteEndpoint endpoint)
        {
            var credentials = CredentialParameterNames(endpoint);
            if (credentials.Count == 0)
            {
                return null;
            }

            var pattern = endpoint.RoutePattern;
            var segments = new string?[pattern.PathSegments.Count];
            var names = new string?[pattern.PathSegments.Count];
            for (var i = 0; i < segments.Length; i++)
            {
                switch (pattern.PathSegments[i].Parts)
                {
                    case [RoutePatternLiteralPart literal]:
                        segments[i] = literal.Content;
                        break;
                    case [RoutePatternParameterPart { IsCatchAll: false, IsOptional: false } parameter]:
                        names[i] = credentials.Remove(parameter.Name) ? parameter.Name : null;
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Route '{pattern.RawText}' carries a credential but has a segment the "
                            + "redactor cannot match; give each segment one literal or one required parameter."
                        );
                }
            }

            if (credentials.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Route '{pattern.RawText}' marks {string.Join(", ", credentials)} with "
                    + $"{nameof(CredentialRouteValueAttribute)}, but the route has no such parameter."
                );
            }

            return new CredentialRoute(segments, names);
        }

        public bool Matches(string[] segments)
        {
            if (segments.Length != Segments.Length)
            {
                return false;
            }

            for (var i = 0; i < segments.Length; i++)
            {
                if (Segments[i] is { } literal && !segments[i].Equals(literal, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <param name="parts">The path split on every slash, empty parts included; they are kept as written.</param>
        public string Redact(string[] parts)
        {
            var index = 0;
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0)
                {
                    continue;
                }

                if (CredentialNames[index++] is { } name)
                {
                    parts[i] = $"{{{name}}}";
                }
            }

            return string.Join('/', parts);
        }

        private static HashSet<string> CredentialParameterNames(RouteEndpoint endpoint) =>
            endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
                ? action.MethodInfo.GetParameters()
                    .Where(p => p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null)
                    .Select(p => p.Name!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
    }
}
