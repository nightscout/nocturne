using System.Net;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     Which answer to a request says that its source limits the rate: a 429, and the status that the
///     request names when its source uses another. <see cref="SourcePace"/> learns of a limit by this rule.
/// </summary>
/// <remarks>
///     Named for each request and not for a source, since the same status can mean something else to another
///     request there.
/// </remarks>
public static class SourceLimit
{
    private static readonly HttpRequestOptionsKey<HttpStatusCode> StatusKey = new("Nocturne.LimitStatus");

    /// <summary>Names <paramref name="status"/> as a limit of the rate when <paramref name="request"/> is answered with it.</summary>
    public static HttpRequestMessage LimitedWith(this HttpRequestMessage request, HttpStatusCode status)
    {
        request.Options.Set(StatusKey, status);
        return request;
    }

    /// <summary>Whether <paramref name="status"/>, answered to <paramref name="request"/>, is a limit of the rate.</summary>
    internal static bool IsLimit(HttpRequestMessage request, HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests
        || (request.Options.TryGetValue(StatusKey, out var named) && named == status);
}
