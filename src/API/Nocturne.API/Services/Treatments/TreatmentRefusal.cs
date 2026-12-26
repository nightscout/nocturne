using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Logging;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// A treatment whose write fails the same way on every attempt is answered as refused, so neither a
/// client resending it nor a connector re-reading it is held on it forever.
/// </summary>
internal static class TreatmentRefusal
{
    /// <summary>
    /// Logs the refusal and words it for the rejected upload. The records written for the treatment
    /// before the refusal stay written.
    /// </summary>
    internal static BulkWriteRejection<Treatment> Reject(ILogger logger, int index, Treatment treatment, Exception refusal)
    {
        var reason = refusal is DbUpdateException db && StoreRefusal.ReasonFor(db) is { } stored ? stored : refusal.Message;
        logger.LogRefused(nameof(Treatment), reason, treatment.DataSource ?? "api", refusal);
        return new BulkWriteRejection<Treatment>(index, treatment, $"{reason}; parts of the treatment may be stored");
    }

    /// <summary>
    /// Words a treatment stored without the doses that cannot be read (<see cref="UnreadDoseFields.LeftOut"/>) for the
    /// rejected uploads. It holds a copy, since naming the stored treatment changes the id of the one written.
    /// </summary>
    internal static BulkWriteRejection<Treatment> StoredInPart(ILogger logger, int index, Treatment treatment)
    {
        var fields = string.Join(" and ", UnreadDoseFields.LeftOut(treatment));
        logger.LogWarning("Stored a treatment from {Origin} without its {Fields}, sent as no number", LogText.Sanitize(treatment.DataSource ?? "api"), fields);
        return new BulkWriteRejection<Treatment>(
            index, treatment.ShallowCopy(), $"Nocturne could not read the {fields} as a number and left it out; the rest of the treatment is stored");
    }
}
