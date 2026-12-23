using Nocturne.API.Helpers;
using Nocturne.Core.Constants;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Clinical.LoopAnalysis;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>
/// Server-side ceilings on how much a V4 read may ask for.
/// </summary>
/// <remarks>
/// <para>
/// The v1 equivalents live in <c>LegacyReadLimits</c> and are deliberately not shared: those
/// ceilings are shaped by Nightscout compatibility, and either set may move without the other.
/// </para>
/// <para>
/// Over-large values are clamped rather than rejected, matching the existing V4 paging behaviour
/// in <c>ProfileController.GetProfileRecords</c>. An over-long date range is rejected instead, by
/// <see cref="RejectDateSpan(ControllerBase, DateTime?, DateTime?, int)"/>: silently narrowing a
/// range would answer a different question than the caller asked. Loop Analysis is the exception:
/// it trims to the most recent <see cref="MaxAnalyticsSpanDays"/> local days and says so with an
/// explicit <c>shortened</c> flag on the range it returns.
/// </para>
/// </remarks>
public static class V4ReadLimits
{
    /// <summary>
    /// The most a daylight saving change moves a zone's offset.
    /// </summary>
    public static readonly TimeSpan DaylightSavingMargin = TimeSpan.FromHours(1);

    /// <summary>
    /// Maximum records a V4 list read may return.
    /// </summary>
    /// <remarks>
    /// An order of magnitude above the largest first-party caller: the report and chart pages ask
    /// for 10,000 per list route, and nothing in the SDKs or connectors asks for more.
    /// </remarks>
    public const int MaxPageSize = 100_000;

    /// <inheritdoc cref="V4ApiLimits.MaxMergedPageWindow"/>
    public const int MaxMergedPageWindow = V4ApiLimits.MaxMergedPageWindow;

    /// <summary>
    /// Maximum records one page of a page-numbered V4 read may return.
    /// </summary>
    /// <remarks>
    /// Three orders of magnitude below <see cref="MaxPageSize"/>, because a route addressing a page
    /// by ordinal exists to back a paged table rather than a bulk export: the alert-history pages
    /// ask for 25 and 50 rows, and pairing a larger page with a page number would also let a caller
    /// reach much further into the table for the same clamp.
    /// </remarks>
    public const int MaxOrdinalPageSize = 100;

    /// <inheritdoc cref="V4ApiLimits.MaxDateSpanDays"/>
    public const int MaxDateSpanDays = V4ApiLimits.MaxDateSpanDays;

    /// <inheritdoc cref="V4ApiLimits.MaxAnalyticsSpanDays"/>
    public const int MaxAnalyticsSpanDays = V4ApiLimits.MaxAnalyticsSpanDays;

    private const int ZoneLookupMarginDays = 2;

    /// <summary>
    /// Maximum span, in days, of an actogram window.
    /// </summary>
    /// <remarks>
    /// The actogram report pads the picker range by 14 days each side for its double plot, so a
    /// picker range at <see cref="MaxDateSpanDays"/> arrives 28 days wider.
    /// </remarks>
    public const int MaxActogramSpanDays = MaxDateSpanDays + 28;

    /// <summary>Clamp a caller-supplied page size to <see cref="MaxPageSize"/>.</summary>
    public static int ClampLimit(int limit) => Math.Clamp(limit, 0, MaxPageSize);

    /// <summary>Normalize a caller-supplied offset to be non-negative.</summary>
    public static int ClampOffset(int offset) => Math.Max(0, offset);

    /// <summary>
    /// The records a merged read may return for a page starting at <paramref name="offset"/>, so
    /// that <paramref name="offset"/> cannot walk past <see cref="MaxMergedPageWindow"/>.
    /// </summary>
    public static int ClampMergedPage(int limit, int offset) =>
        Math.Clamp(limit, 0, MaxMergedPageWindow - Math.Min(ClampOffset(offset), MaxMergedPageWindow));

    /// <summary>
    /// Clamp a caller-supplied page size on a page-numbered read to <see cref="MaxOrdinalPageSize"/>.
    /// </summary>
    /// <remarks>
    /// The floor is one rather than zero: a page-numbered read reports a page count derived from the
    /// page size, so a zero page size has no meaning on this shape.
    /// </remarks>
    public static int ClampPageSize(int pageSize) => Math.Clamp(pageSize, 1, MaxOrdinalPageSize);

    /// <summary>
    /// Clamp a caller-supplied 1-based page number so the offset it implies stays within the first
    /// <see cref="MaxPageSize"/> records.
    /// </summary>
    /// <remarks>
    /// A page number is multiplied by the page size to reach an offset, so leaving it unbounded
    /// leaves the skip unbounded — and past <see cref="int"/> it wraps negative. Pass
    /// <paramref name="pageSize"/> already through <see cref="ClampPageSize"/>.
    /// </remarks>
    public static int ClampPageNumber(int page, int pageSize) =>
        Math.Clamp(page, 1, MaxPageSize / Math.Clamp(pageSize, 1, MaxPageSize));

    /// <summary>
    /// Rejects a range read whose bounds are further apart than <paramref name="maxDays"/>.
    /// </summary>
    /// <remarks>
    /// A client cuts a range of <paramref name="maxDays"/> local calendar days from the first
    /// midnight to the last millisecond of the last day, and a daylight saving change inside it
    /// makes that span up to <see cref="DaylightSavingMargin"/> longer in UTC, so the check allows
    /// that margin.
    /// </remarks>
    /// <returns>The error response to return, or <c>null</c> when the range is usable.</returns>
    public static ObjectResult? RejectDateSpan(
        this ControllerBase controller, DateTime? from, DateTime? to, int maxDays = MaxDateSpanDays) =>
        from is { } start && to is { } end && end - start > TimeSpan.FromDays(maxDays) + DaylightSavingMargin
            ? DateSpanProblem(controller, maxDays)
            : null;

    /// <inheritdoc cref="RejectDateSpan(ControllerBase, DateTime?, DateTime?, int)"/>
    /// <remarks>
    /// The difference is taken in <see cref="double"/> because two caller-supplied
    /// <see cref="long"/> bounds can be far enough apart to overflow a <see cref="long"/> subtraction.
    /// </remarks>
    public static ObjectResult? RejectDateSpan(
        this ControllerBase controller, long fromMills, long toMills, int maxDays = MaxDateSpanDays) =>
        (double)toMills - fromMills > (double)maxDays * TimeSpan.MillisecondsPerDay
            ? DateSpanProblem(controller, maxDays)
            : null;

    /// <summary>
    /// Reads the <c>sort</c> of a V4 list: <c>timestamp_desc</c> or <c>timestamp_asc</c>.
    /// </summary>
    /// <returns>The error response to return, or <c>null</c> when the sort is usable.</returns>
    public static ObjectResult? RejectInvalidSort(this ControllerBase controller, string sort, out bool descending)
    {
        descending = sort == "timestamp_desc";
        return sort is "timestamp_desc" or "timestamp_asc"
            ? null
            : controller.BadRequestProblem($"Invalid sort value '{LogText.Quote(sort)}'. Must be 'timestamp_asc' or 'timestamp_desc'.");
    }

    /// <summary>
    /// Reads the <c>sort</c> of a V4 list and clamps its paging window to this class's ceilings.
    /// </summary>
    /// <returns>The error response to return, or <c>null</c> when the query is usable.</returns>
    public static ObjectResult? PrepareListPage(
        this ControllerBase controller, string sort, ref int limit, ref int offset, out bool descending)
    {
        if (controller.RejectInvalidSort(sort, out descending) is { } invalid)
            return invalid;

        limit = ClampLimit(limit);
        offset = ClampOffset(offset);
        return null;
    }

    /// <summary>
    /// Rejects a CGM comparison or sleep trends range that covers more than
    /// <see cref="MaxAnalyticsSpanDays"/> days in the tenant's zone.
    /// </summary>
    /// <remarks>
    /// The zone is looked up only when the span in UTC is within <see cref="ZoneLookupMarginDays"/>
    /// of the cap, because outside that band no zone offset can change the answer. A tenant with no
    /// zone counts UTC days: the CGM comparison client cuts its days in UTC when the patient has no
    /// zone.
    /// </remarks>
    /// <returns>The error response to return, or <c>null</c> when the range is usable.</returns>
    public static async Task<ObjectResult?> RejectAnalyticsSpanAsync(
        this ControllerBase controller, DateTime? from, DateTime? to, TenantClockResolver tenantClock, CancellationToken ct)
    {
        if (from is not { } start || to is not { } end)
            return null;

        var spanDays = (end - start).TotalDays;
        if (spanDays < MaxAnalyticsSpanDays - ZoneLookupMarginDays)
            return null;
        if (spanDays > MaxAnalyticsSpanDays + ZoneLookupMarginDays)
            return DateSpanProblem(controller, MaxAnalyticsSpanDays);

        var (zone, _) = await tenantClock.ResolveAsync(ct);
        return controller.RejectLocalDaySpan(start, end, zone ?? TimeZoneInfo.Utc, MaxAnalyticsSpanDays);
    }

    /// <summary>
    /// Rejects a range read that covers more than <paramref name="maxDays"/> calendar days in
    /// <paramref name="zone"/>, counting the day of <paramref name="from"/> through the day of
    /// <paramref name="to"/> inclusive.
    /// </summary>
    /// <remarks>
    /// Bounds are read as UTC instants, which is what a query-bound <see cref="DateTime"/> with no
    /// offset is taken to be elsewhere in V4.
    /// </remarks>
    /// <returns>The error response to return, or <c>null</c> when the range is usable.</returns>
    public static ObjectResult? RejectLocalDaySpan(
        this ControllerBase controller, DateTime? from, DateTime? to, TimeZoneInfo zone, int maxDays)
    {
        if (from is not { } start || to is not { } end)
            return null;

        var (firstDay, lastDay) = LocalSlotBinning.LocalDaySpan(start, end, zone);
        return lastDay.DayNumber - firstDay.DayNumber + 1 > maxDays
            ? DateSpanProblem(controller, maxDays)
            : null;
    }

    /// <summary>
    /// Rejects a window in Unix milliseconds that ends at or before its start.
    /// </summary>
    /// <returns>The error response to return, or <c>null</c> when the window is usable.</returns>
    public static ObjectResult? RejectEmptyWindow(this ControllerBase controller, long startTime, long endTime) =>
        endTime <= startTime
            ? controller.BadRequestProblem("endTime must be greater than startTime")
            : null;

    /// <summary>
    /// Rejects a <c>startDate</c>/<c>endDate</c> range with a bound left unset, or one that ends at
    /// or before its start.
    /// </summary>
    /// <returns>The error response to return, or <c>null</c> when the range is usable.</returns>
    public static ObjectResult? RejectEmptyDateRange(this ControllerBase controller, DateTime startDate, DateTime endDate)
    {
        if (startDate == default || endDate == default)
            return controller.BadRequestProblem("startDate and endDate must be later than 0001-01-01.");

        return endDate <= startDate
            ? controller.BadRequestProblem("endDate must be after startDate.")
            : null;
    }

    private static ObjectResult DateSpanProblem(ControllerBase controller, int maxDays) =>
        controller.BadRequestProblem($"Date range must not exceed {maxDays} days.");
}

/// <remarks>
/// Apart from <see cref="V4ReadLimits"/>: <c>V4ReadLimitCoverageTests</c> takes any call into that
/// class as a clamp.
/// </remarks>
public static class V4Problems
{
    /// <summary>
    /// The 400 problem a V4 action answers a refused request with. A client that reads the title or an
    /// extension, such as <c>error</c>, keeps it by naming it here.
    /// </summary>
    public static ObjectResult BadRequestProblem(
        this ControllerBase controller,
        string? detail,
        string? title = "Bad Request",
        IReadOnlyDictionary<string, object?>? extensions = null) =>
        controller.Problem(
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            title: title,
            extensions: extensions?.ToDictionary());

    /// <summary>The 400 problem an enrolment answers with when a member of the tenant holds its username.</summary>
    public static ObjectResult UsernameTaken(this ControllerBase controller) =>
        controller.BadRequestProblem(UsernameRules.TakenMessage);

    /// <summary>
    /// The 400 problem a V4 action answers refused fields with, each field's reasons under its name.
    /// A null title keeps <see cref="ValidationProblemDetails"/>'s own.
    /// </summary>
    public static ActionResult BadRequestValidationProblem(
        this ControllerBase controller,
        IEnumerable<KeyValuePair<string, string[]>> errors,
        string? title = null,
        IReadOnlyDictionary<string, object?>? extensions = null)
    {
        var problem = new ValidationProblemDetails(errors.ToDictionary()) { Status = StatusCodes.Status400BadRequest };
        if (title is not null)
            problem.Title = title;
        foreach (var (key, value) in extensions ?? new Dictionary<string, object?>())
            problem.Extensions[key] = value;
        return controller.ValidationProblem(problem);
    }

    /// <summary>The <see cref="ProblemCodeExtensions.CodeExtension"/> a client tells this refusal apart by, whatever the detail says.</summary>
    public const string SecretEncryptionNotConfiguredCode = "secret_encryption_not_configured";

    /// <summary>The fixed detail of the 400 answered for a <see cref="SecretEncryptionNotConfiguredException"/>, whose own message is written for the operator.</summary>
    public const string SecretEncryptionNotConfiguredDetail = "Secret encryption is not set up on this server.";
}
