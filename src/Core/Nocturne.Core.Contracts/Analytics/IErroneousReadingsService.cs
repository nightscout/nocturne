using Nocturne.Core.Models.Analytics;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Lists what the sensor flagged in a window, grouped into episodes
/// (<c>ErroneousReadingEpisodes</c>). Read-only.
/// </summary>
public interface IErroneousReadingsService
{
    /// <param name="categories">What the report is built from; a category left out is not read.</param>
    Task<ErroneousReadingsReport> GetAsync(
        DateTime from, DateTime to, ErroneousReadingsCategories categories, CancellationToken ct = default);
}
