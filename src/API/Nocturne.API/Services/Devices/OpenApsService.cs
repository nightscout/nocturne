using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Devices;

/// <inheritdoc cref="IOpenApsService"/>
public class OpenApsService : IOpenApsService
{
    /// <summary>
    /// Finds active OpenAPS offline marker
    /// Implements the legacy findOfflineMarker() functionality with 1:1 compatibility
    /// </summary>
    public Treatment? FindOfflineMarker(IEnumerable<Treatment> treatments, DateTime currentTime)
    {
        if (treatments == null)
            return null;

        var now = currentTime.ToMills();
        return treatments
            .Where(treatment => treatment.EventType == TreatmentTypes.OpenApsOffline)
            .Where(treatment =>
            {
                // In milliseconds: AAPS sends a length with no end that is past the last DateTime.
                var start = (double)treatment.Mills;
                var end = start + (treatment.Duration ?? 0) * 60_000;
                return start <= now && end >= now;
            })
            .OrderByDescending(treatment => treatment.Mills)
            .FirstOrDefault();
    }
}
