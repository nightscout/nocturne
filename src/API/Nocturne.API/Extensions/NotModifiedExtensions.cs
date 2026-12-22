using System.Globalization;
using Microsoft.AspNetCore.Mvc;

namespace Nocturne.API.Extensions;

public static class NotModifiedExtensions
{
    /// <summary>A 304 with no body.</summary>
    /// <remarks>
    /// Kestrel throws on a body written to a 304 once the headers are out, and closes the connection under the
    /// client's next request.
    /// </remarks>
    public static StatusCodeResult NotModified(this ControllerBase controller) =>
        controller.StatusCode(StatusCodes.Status304NotModified);

    /// <summary>The instant the request's <c>If-Modified-Since</c> names, in UTC, or null when it names none that parses.</summary>
    public static DateTimeOffset? IfModifiedSince(this HttpRequest request) =>
        DateTimeOffset.TryParse(
            request.Headers.IfModifiedSince.FirstOrDefault(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var since)
            ? since
            : null;

    /// <summary>
    /// Sends <paramref name="lastWrite"/>, the time of the last write to what is served, as <c>Last-Modified</c>, to
    /// the whole second, and answers 304 when the request's <c>If-Modified-Since</c> names that second or a later one,
    /// so the client holds what would be served.
    /// </summary>
    /// <returns>The 304, or null when the body is to be sent.</returns>
    /// <remarks>
    /// <para>
    /// Both headers name whole seconds, so the stamp is compared truncated to its second: compared to the millisecond,
    /// a <c>Last-Modified</c> echoed back is earlier than the change it names, and no read would ever be answered 304.
    /// </para>
    /// <para>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 sends <c>Last-Modified</c> on every read. A second that is not over can
    /// still take a write after this read, and the truncated stamp would not tell that write from the ones this read
    /// serves: a poller echoing a <c>Last-Modified</c> sent in that second would be answered 304 over the write, and
    /// keep the older document (a replaced token) until something else changed. So while the second of the last change
    /// runs, no <c>Last-Modified</c> is sent and no 304 answered: the poller reads the whole document once more, and
    /// gets a <c>Last-Modified</c> that no later write can share on its next read. A client that sends its own fetch
    /// time instead of the header it was sent can still miss a write later in the second it fetched in, as with any
    /// stamp kept to the second.
    /// </para>
    /// </remarks>
    public static StatusCodeResult? NotModifiedSinceWrite(
        this ControllerBase controller, DateTimeOffset lastWrite, TimeProvider time)
    {
        var second = lastWrite.ToUnixTimeSeconds();
        if (second >= time.GetUtcNow().ToUnixTimeSeconds())
            return null;

        controller.Response.Headers.LastModified =
            DateTimeOffset.FromUnixTimeSeconds(second).ToString("R", CultureInfo.InvariantCulture);
        return controller.Request.IfModifiedSince()?.ToUnixTimeSeconds() >= second ? controller.NotModified() : null;
    }
}
