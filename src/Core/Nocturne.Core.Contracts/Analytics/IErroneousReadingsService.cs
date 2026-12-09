using Nocturne.Core.Models.Analytics;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Lists what the sensor flagged and what a person marked as inaccurate in a window, grouped into
/// episodes (<c>ErroneousReadingEpisodes</c>). Read-only.
/// </summary>
public interface IErroneousReadingsService
{
    /// <param name="categories">What the report is built from; a category left out is not read.</param>
    Task<ErroneousReadingsReport> GetAsync(
        DateTime from, DateTime to, ErroneousReadingsCategories categories, CancellationToken ct = default);

    /// <summary>
    /// The local day <paramref name="date"/> on the patient's calendar, as <see cref="GetAsync"/> cuts it, with no
    /// episode when nothing starts in it: the day a person opens to mark a period. Null is today on that calendar.
    /// </summary>
    Task<ErroneousReadingsDay> GetDayAsync(
        DateOnly? date, ErroneousReadingsCategories categories, CancellationToken ct = default);
}
