using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Configuration;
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

    /// <summary>
    /// The treatments in <paramref name="body"/>, a refused upload of one or a list of them, that hold a dose that is no
    /// number, worded for the rejected uploads. They are read as v1 reads them, which leaves out what cannot be read.
    /// One that deletes a treatment (<c>isValid: false</c>) loses no dose.
    /// </summary>
    internal static IReadOnlyList<BulkWriteRejection<Treatment>> Unread(ILogger logger, JsonElement body)
    {
        JsonElement[] documents = body.ValueKind switch
        {
            JsonValueKind.Object => [body],
            JsonValueKind.Array => [.. body.EnumerateArray().Where(document => document.ValueKind == JsonValueKind.Object)],
            _ => [],
        };
        return
        [
            .. documents
                .Select(document => NightscoutUploadBody.ReadObject<Treatment>(document, (treatment, identifier) => treatment.Id = identifier))
                .OfType<Treatment>()
                .Where(treatment => treatment.IsValid != false && treatment.UnreadDosesAsSent is not null)
                .Select((treatment, index) => Unread(logger, index, treatment, "refused the treatment")),
        ];
    }

    /// <summary>
    /// <paramref name="stored"/> with the doses that are no number of a refused <paramref name="change"/> to it, worded for
    /// the rejected uploads, or null when the change holds none.
    /// </summary>
    internal static BulkWriteRejection<Treatment>? Unread(ILogger logger, Treatment stored, JsonElement change)
    {
        if (change.ValueKind != JsonValueKind.Object)
            return null;

        var shown = stored.ShallowCopy();
        UnreadDoseFields.KeepSent(shown, change);
        return shown.UnreadDosesAsSent is null
            ? null
            : Unread(logger, 0, shown, "refused the change; the stored treatment is as it was");
    }

    /// <remarks>The log names the fields and never what was sent in them.</remarks>
    private static BulkWriteRejection<Treatment> Unread(ILogger logger, int index, Treatment treatment, string outcome)
    {
        var fields = string.Join(" and ", UnreadDoseFields.NamesOf(treatment.UnreadDosesAsSent!));
        logger.LogWarning("Refused a treatment from {Origin} for its {Fields}, sent as no number", LogText.Sanitize(treatment.DataSource ?? "api"), fields);
        return new BulkWriteRejection<Treatment>(index, treatment, $"Nocturne could not read the {fields} as a number and {outcome}");
    }
}
