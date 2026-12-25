using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>The boluses a calculation of insulin on board reads.</summary>
public static class ActingBoluses
{
    /// <summary>
    /// The boluses dated from <paramref name="from"/> to <paramref name="to"/>, and the extended ones that started
    /// before <paramref name="from"/> and still ran then, in time order. <paramref name="limit"/> counts the first only.
    /// </summary>
    public static async Task<List<Bolus>> ReadActingAsync(
        this IBolusRepository boluses, DateTime from, DateTime to, int limit, bool descending, CancellationToken ct)
    {
        var running = await boluses.GetExtendedRunningAtAsync(from, ct);
        var dated = await boluses.GetAsync(
            from: from, to: to, device: null, source: null, limit: limit, offset: 0, descending: descending, ct: ct);
        return descending ? [.. dated, .. running.Reverse()] : [.. running, .. dated];
    }
}
