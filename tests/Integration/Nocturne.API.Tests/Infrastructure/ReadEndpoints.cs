using System.Globalization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>The GET endpoints of the API, for a test that holds for every read.</summary>
internal static class ReadEndpoints
{
    private static IEnumerable<RouteEndpoint> Gets(IServiceProvider services) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true);

    /// <summary>The routes <see cref="Urls"/> leaves out, since they have a parameter that <paramref name="values"/> does not name.</summary>
    public static List<string> LeftOut(IServiceProvider services, IReadOnlyDictionary<string, string> values) =>
        [.. Gets(services)
            .Where(e => !e.RoutePattern.Parameters.All(p => values.ContainsKey(p.Name)))
            .Select(e => e.RoutePattern.RawText!.TrimStart('/'))
            .Distinct()
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The address of each GET over <c>[from, to]</c>: a parameter that is a time gets one of the two by its name, and one
    /// that <paramref name="values"/> names gets that value. A route with a parameter no value is given for is left out.
    /// </summary>
    public static List<string> Urls(
        IServiceProvider services, DateTimeOffset from, DateTimeOffset to, IReadOnlyDictionary<string, string>? values = null)
    {
        values ??= new Dictionary<string, string>();
        return [.. Gets(services)
            .Where(e => e.RoutePattern.Parameters.All(p => values.ContainsKey(p.Name)))
            .Select(e => $"/{RouteOf(e)}?{string.Join('&', QueryOf(e))}")
            .Distinct()];

        string RouteOf(RouteEndpoint endpoint) => string.Join('/', endpoint.RoutePattern.PathSegments.Select(segment =>
            string.Concat(segment.Parts.Select(part => part switch
            {
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal => literal.Content,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternSeparatorPart separator => separator.Content,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternParameterPart parameter => values[parameter.Name],
                _ => "",
            }))));

        IEnumerable<string> QueryOf(RouteEndpoint endpoint) =>
            (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo.GetParameters() ?? [])
                .Where(p => endpoint.RoutePattern.GetParameter(p.Name!) is null)
                .Select(p => ValueOf(p.Name!, Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType) is { } value
                    ? $"{p.Name}={value}"
                    : null)
                .OfType<string>();

        string? ValueOf(string name, Type type)
        {
            if (values.TryGetValue(name, out var given))
                return given;
            var isEnd = name.Contains("to", StringComparison.OrdinalIgnoreCase) || name.Contains("end", StringComparison.OrdinalIgnoreCase);
            var at = isEnd ? to : from;
            if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
                return at.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            if (type == typeof(DateOnly))
                return at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return type == typeof(long) ? at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) : null;
        }
    }
}
