using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Services.Analytics;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// A report's <c>startDate</c>/<c>endDate</c> range as UTC instants, no longer than
/// <see cref="V4ReadLimits.MaxDateSpanDays"/>, with the tenant's clock.
/// </summary>
public readonly record struct AnalyticsWindow(DateTime StartUtc, DateTime EndUtc, TenantClock Clock);

public static class AnalyticsWindowExtensions
{
    /// <summary>
    /// Reads a report's date range, or the response that rejects it
    /// (<see cref="V4ReadLimits.RejectDateSpan(ControllerBase, DateTime?, DateTime?, int)"/>).
    /// </summary>
    /// <remarks>
    /// The bounds are stamped UTC because a query-bound date with no offset arrives as
    /// <see cref="DateTimeKind.Unspecified"/>: Npgsql rejects that against <c>timestamptz</c>, and a
    /// <see cref="DateTimeOffset"/> made from it takes the server's local offset, which throws near
    /// <see cref="DateTime.MinValue"/> and <see cref="DateTime.MaxValue"/>.
    /// </remarks>
    public static async Task<(ObjectResult? Rejected, AnalyticsWindow Window)> ResolveAnalyticsWindowAsync(
        this ControllerBase controller,
        DateTime startDate,
        DateTime endDate,
        TenantClockResolver tenantClock,
        CancellationToken ct)
    {
        if (controller.RejectDateSpan(startDate, endDate) is { } overlong)
            return (overlong, default);

        return (null, new AnalyticsWindow(
            DateTime.SpecifyKind(startDate, DateTimeKind.Utc),
            DateTime.SpecifyKind(endDate, DateTimeKind.Utc),
            await tenantClock.ResolveAsync(ct)));
    }
}
