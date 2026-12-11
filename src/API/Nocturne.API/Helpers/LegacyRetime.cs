using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// How a change moves a legacy treatment, on every path that changes one: only a <c>created_at</c> the
/// change names moves it. Upstream computes <c>mills</c> on load and never stores it, so a <c>mills</c> the
/// change sends gives no time.
/// </summary>
public static class LegacyRetime
{
    private const string CreatedAt = "created_at";

    /// <summary>
    /// Makes the change <paramref name="merge"/> applies to <paramref name="treatment"/>, which names
    /// <paramref name="fields"/> by wire name. When they name <c>created_at</c>, the treatment's time is the
    /// one its fields give after the change, settled by <see cref="IDocumentProcessingService.ProcessTimestamp"/>;
    /// otherwise it keeps its time.
    /// </summary>
    /// <returns>
    /// False when the change names <c>created_at</c> and leaves no time to read, which
    /// <see cref="IDocumentProcessingService.ProcessTimestamp"/> dates now.
    /// </returns>
    public static bool Change(
        Treatment treatment, IEnumerable<string> fields, Action merge, IDocumentProcessingService processing)
    {
        if (!fields.Contains(CreatedAt, StringComparer.Ordinal))
        {
            var mills = treatment.Mills;
            merge();
            treatment.Mills = mills;
            return true;
        }

        merge();
        treatment.Mills = 0;
        var readable = UploaderTimestamp.TryParse(treatment.Created_at, out _);
        processing.ProcessTimestamp(treatment);
        return readable;
    }
}
