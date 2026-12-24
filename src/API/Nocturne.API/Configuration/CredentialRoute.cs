using System.Reflection;
using Microsoft.AspNetCore.Routing.Patterns;
using Nocturne.API.Attributes;

namespace Nocturne.API.Configuration;

/// <summary>
/// A route whose path holds a credential: an API action with a <see cref="CredentialRouteValueAttribute"/>
/// parameter, or a page of <see cref="CredentialPages"/>.
/// </summary>
/// <param name="Segments">A literal, or null for a parameter.</param>
/// <param name="CredentialNames">The parameter name at each credential segment, else null.</param>
public sealed record CredentialRoute(string?[] Segments, string?[] CredentialNames)
{
    private int LastCredential => Array.FindLastIndex(CredentialNames, name => name is not null);

    /// <summary>
    /// The literals another route has in the place of this route's last credential, such as
    /// <c>starter</c> beside <c>clockfaces/{id}</c>. A path with one there holds no credential.
    /// </summary>
    public IReadOnlyList<string> Except { get; private init; } = [];

    /// <summary>
    /// The credential routes of <paramref name="routes"/>, each with its <see cref="Except"/> taken
    /// from all of them. A route with no action, or whose action marks no parameter, holds none.
    /// </summary>
    public static IReadOnlyList<CredentialRoute> From(IEnumerable<(RoutePattern Pattern, MethodInfo? Action)> routes)
    {
        var all = routes.ToList();
        return WithExcepts(
            all.Select(route => From(route.Pattern, route.Action)).OfType<CredentialRoute>(),
            all.Select(route => route.Pattern.PathSegments.Select(Literal).ToArray()).ToList());
    }

    /// <summary>
    /// <paramref name="routes"/> with their <see cref="Except"/>. <paramref name="siblings"/> holds the segments of every
    /// route served beside them, null for one that is no literal.
    /// </summary>
    public static IReadOnlyList<CredentialRoute> WithExcepts(
        IEnumerable<CredentialRoute> routes,
        IReadOnlyCollection<string?[]> siblings) =>
        [.. routes.Select(route => route with { Except = route.LiteralsBeside(siblings) })];

    /// <summary>
    /// The path up to the last credential, which every path below it shares: <c>{name}</c> for a
    /// credential and <c>*</c> for any other parameter.
    /// </summary>
    public string Prefix =>
        "/" + string.Join('/', Segments
            .Take(LastCredential + 1)
            .Select((segment, i) => segment ?? (CredentialNames[i] is { } name ? $"{{{name}}}" : "*")));

    public int PrefixLength => LastCredential + 1;

    /// <summary>
    /// Whether the path starts with the route up to its last credential, and so holds one there, whether
    /// or not a route answers the rest of it.
    /// </summary>
    /// <param name="segments">The path's segments, decoded, with the empty ones dropped.</param>
    public bool HoldsCredential(string[] segments) =>
        segments.Length >= PrefixLength
        && StartsWith(segments, PrefixLength)
        && !Except.Contains(segments[LastCredential], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the path is this route's, in every segment.</summary>
    /// <param name="segments"><inheritdoc cref="HoldsCredential" path="/param[@name='segments']"/></param>
    public bool Matches(string[] segments) =>
        segments.Length == Segments.Length && StartsWith(segments, segments.Length);

    private bool StartsWith(string[] segments, int count)
    {
        for (var i = 0; i < count; i++)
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
        for (var i = 0; i < parts.Length && index < PrefixLength; i++)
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

    private static CredentialRoute? From(RoutePattern pattern, MethodInfo? action)
    {
        var credentials = CredentialParameterNames(action);
        if (credentials.Count == 0)
        {
            return null;
        }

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

    private static string? Literal(RoutePatternPathSegment segment) =>
        segment.Parts is [RoutePatternLiteralPart literal] ? literal.Content : null;

    private string[] LiteralsBeside(IReadOnlyCollection<string?[]> siblings)
    {
        var credential = LastCredential;
        return siblings
            .Where(sibling => sibling.Length > credential
                && sibling.Take(credential).SequenceEqual(Segments.Take(credential), StringComparer.OrdinalIgnoreCase))
            .Select(sibling => sibling[credential])
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static HashSet<string> CredentialParameterNames(MethodInfo? action) =>
        action is null
            ? []
            : action.GetParameters()
                .Where(p => p.GetCustomAttribute<CredentialRouteValueAttribute>() is not null)
                .Select(p => p.Name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
