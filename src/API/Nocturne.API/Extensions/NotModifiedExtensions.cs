using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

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

    /// <summary>
    /// The instant the request's <c>If-Modified-Since</c> names, read as UTC when it gives no zone, or null when it
    /// names none that parses.
    /// </summary>
    public static DateTimeOffset? IfModifiedSince(this HttpRequest request) =>
        DateTimeOffset.TryParse(
            request.Headers.IfModifiedSince.FirstOrDefault(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var since)
            ? since
            : null;

    /// <summary>
    /// Stamps <c>Last-Modified</c> from the newest entry, the first of <paramref name="entries"/>, and answers a
    /// satisfied <c>If-Modified-Since</c> with a 304. An empty result is never a 304, as in Nightscout's
    /// <c>format_entries</c>.
    /// </summary>
    /// <returns>The 304 result, or <see langword="null"/> when the body should be sent.</returns>
    /// <remarks>
    /// Compared to the millisecond, as Nightscout 15.0.9 compares it, and not to the second as
    /// <see cref="NotModifiedSinceWrite"/> does: the stamp is the reading's own time, not a
    /// write's. A newest reading at a fraction of a second is therefore sent again to a client that echoes the
    /// <c>Last-Modified</c> it was sent, which names the start of that second.
    /// </remarks>
    public static StatusCodeResult? NotModifiedSinceNewest(this ControllerBase controller, Entry[] entries)
    {
        var lastModified = entries.Length > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(entries[0].Mills)
            : DateTimeOffset.UtcNow;
        controller.Response.Headers.LastModified = lastModified.ToString("R", CultureInfo.InvariantCulture);

        return entries.Length > 0 && lastModified <= controller.Request.IfModifiedSince()
            ? controller.NotModified()
            : null;
    }

    /// <summary>
    /// Sends <paramref name="lastWrite"/>, the time of the last write to what is served, as <c>Last-Modified</c>, to
    /// the whole second, and answers 304 when the request's <c>If-Modified-Since</c> names that second or a later one.
    /// Every answer tells a cache to ask again before it reuses the document.
    /// </summary>
    /// <param name="controller">The controller answering the read.</param>
    /// <param name="lastWrite">The time of the last write, or null when it is not known: the body is then always sent.</param>
    /// <param name="time">The clock <paramref name="lastWrite"/> is judged against.</param>
    /// <returns>The 304, or null when the body is to be sent.</returns>
    /// <remarks>
    /// <para>
    /// Both headers name whole seconds, so the stamp is compared truncated to its second: compared to the millisecond,
    /// a <c>Last-Modified</c> echoed back is earlier than the change it names, and no read would ever be answered 304.
    /// </para>
    /// <para>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 sends <c>Last-Modified</c> on every read. Another write can be stamped in
    /// the same second and appear after this read, since a row is stamped before its transaction commits
    /// (<see cref="HistoryHorizon"/>), and the truncated stamp would not tell the two apart: a poller echoing it would be
    /// answered 304 over the later write, and keep the older document (a replaced token) until something else changed.
    /// So no <c>Last-Modified</c> is sent and no 304 answered until the second of the last write has been over for the
    /// <see cref="HistoryCommitMargin"/>.
    /// </para>
    /// <para>
    /// A write is still missed when its commit, the read that passed it over and the skew between API clocks together
    /// take longer than the margin, as a long transaction can. A client that sends its own fetch time instead of the
    /// header it was sent can also miss a write stamped by then that it was not sent.
    /// </para>
    /// <para>
    /// With a <c>Last-Modified</c> and no <c>Cache-Control</c>, a cache may work out for itself how long to reuse the
    /// answer, and serve the old document meanwhile.
    /// </para>
    /// </remarks>
    public static StatusCodeResult? NotModifiedSinceWrite(
        this ControllerBase controller, DateTimeOffset? lastWrite, TimeProvider time)
    {
        controller.Response.Headers.CacheControl = "private, no-cache";

        var margin = controller.HttpContext.RequestServices?.GetService<HistoryCommitMargin>()?.Value ?? HistoryCommitMargin.Default;
        if (lastWrite?.ToUnixTimeSeconds() is not { } second
            || second >= (time.GetUtcNow() - margin).ToUnixTimeSeconds())
            return null;

        controller.Response.Headers.LastModified =
            DateTimeOffset.FromUnixTimeSeconds(second).ToString("R", CultureInfo.InvariantCulture);
        return controller.Request.IfModifiedSince()?.ToUnixTimeSeconds() >= second ? controller.NotModified() : null;
    }
}
