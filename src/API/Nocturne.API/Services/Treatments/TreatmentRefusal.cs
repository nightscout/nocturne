using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Uploads;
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

    /// <summary>Parts <paramref name="treatments"/> into those with a time a date can hold and the others, which are refused.</summary>
    internal static (List<Treatment> Dated, IReadOnlyList<BulkWriteRejection<Treatment>> Refused) SplitByTime(
        ILogger logger, IReadOnlyList<Treatment> treatments)
    {
        var (dated, refused) = UnstorableText.Split(treatments, UnstorableText.TimeReasonFor);
        foreach (var source in refused.GroupBy(r => r.Record.DataSource))
            logger.LogWarning(
                "Refused {Count} treatments from {Origin}: {Reason}", source.Count(), LogText.Sanitize(source.Key ?? "api"), RepresentableInstant.Message);
        return (dated, refused);
    }

    /// <summary>
    /// Words a treatment stored without the doses that cannot be read (<see cref="UnreadDoseFields.LeftOut"/>) for the
    /// rejected uploads. It holds a copy, since naming the stored treatment changes the id of the one written.
    /// </summary>
    internal static BulkWriteRejection<Treatment> StoredInPart(ILogger logger, int index, Treatment treatment) =>
        StoredInPart(logger, index, treatment, UnreadDoseFields.LeftOut(treatment));

    /// <summary>
    /// The same for a change to a stored treatment, by the doses it <paramref name="lost"/> (<see cref="UnreadDoseFields.LostOfSent"/>).
    /// </summary>
    internal static BulkWriteRejection<Treatment> ChangedInPart(ILogger logger, Treatment treatment, IReadOnlyList<string> lost) =>
        StoredInPart(logger, 0, treatment, lost) with { Change = string.Join(",", lost) };

    internal static BulkWriteRejection<Treatment> StoredInPart(
        ILogger logger, int index, Treatment treatment, IReadOnlyList<string> lost)
    {
        var fields = string.Join(" and ", lost);
        logger.LogWarning("Stored a treatment from {Origin} without its {Fields}, sent as no number", LogText.Sanitize(treatment.DataSource ?? "api"), fields);
        return new BulkWriteRejection<Treatment>(
            index, treatment.ShallowCopy(), $"Nocturne could not read the {fields} as a number and left it out; the rest of the treatment is stored");
    }

    /// <summary>The most treatments one upload may hold. A longer one is refused for its length, so none of it is told of.</summary>
    private const int MaxUpload = 1000;

    /// <summary>
    /// The treatments in <paramref name="body"/>, a refused upload of one or a list of them, that lose a dose that is no
    /// number, worded for the rejected uploads. They are read as v1 reads them, which leaves out what cannot be read.
    /// One that deletes a treatment (<c>isValid: false</c>) loses no dose.
    /// </summary>
    /// <param name="logger">Told of each, without what was sent.</param>
    /// <param name="body">The upload.</param>
    /// <param name="readWith">What it was refused by.</param>
    /// <param name="id">The id the request names the treatment by, over any in the body.</param>
    internal static IReadOnlyList<BulkWriteRejection<Treatment>> Unread(
        ILogger logger, JsonElement body, JsonSerializerOptions readWith, string? id = null)
    {
        JsonElement[] documents = body.ValueKind switch
        {
            JsonValueKind.Object => [body],
            JsonValueKind.Array when body.GetArrayLength() <= MaxUpload =>
                [.. body.EnumerateArray().Where(document => document.ValueKind == JsonValueKind.Object)],
            _ => [],
        };
        var refused = new List<BulkWriteRejection<Treatment>>();
        foreach (var document in documents)
        {
            if (NightscoutUploadBody.ReadObject<Treatment>(document, (read, identifier) => read.Id = identifier) is not { } treatment
                || treatment.IsValid == false)
                continue;
            treatment.Id = id ?? treatment.Id;
            UnreadDoseFields.KeepSent(treatment, document, field => Refuses(readWith, field));
            if (Refused(logger, refused.Count, treatment, "refused the upload; nothing of it is stored") is { } rejection)
                refused.Add(rejection);
        }

        return refused;
    }

    /// <summary>
    /// <paramref name="stored"/> with the doses that are no number of a refused <paramref name="change"/> to it, worded for
    /// the rejected uploads, or null when the change loses none.
    /// </summary>
    internal static BulkWriteRejection<Treatment>? UnreadChange(
        ILogger logger, Treatment stored, JsonElement change, JsonSerializerOptions readWith)
    {
        if (change.ValueKind != JsonValueKind.Object)
            return null;

        var shown = stored.ShallowCopy();
        // As a patch that is stored names it, which is the id its app gave it.
        shown.Id = stored.LegacyId ?? stored.Id;
        UnreadDoseFields.KeepSent(shown, change, field => Refuses(readWith, field));
        return Refused(logger, 0, shown, "refused the change; the stored treatment is as it was") is { } refused
            ? refused with { Change = string.Join(",", UnreadDoseFields.LostOfSent(shown, refused: true)) }
            : null;
    }

    /// <remarks>The log names the fields and never what was sent in them.</remarks>
    private static BulkWriteRejection<Treatment>? Refused(ILogger logger, int index, Treatment treatment, string outcome)
    {
        if (UnreadDoseFields.LostOfSent(treatment, refused: true) is not { Count: > 0 } lost)
            return null;

        var fields = string.Join(" and ", lost);
        logger.LogWarning("Refused a treatment from {Origin} for its {Fields}, sent as no number", LogText.Sanitize(treatment.DataSource ?? "api"), fields);
        return new BulkWriteRejection<Treatment>(index, treatment, $"Nocturne could not read the {fields} as a number and {outcome}");
    }

    private static bool Refuses(JsonSerializerOptions reader, JsonProperty field)
    {
        try
        {
            new JsonObject { [field.Name] = JsonNode.Parse(field.Value.GetRawText()) }.Deserialize<Treatment>(reader);
            return false;
        }
        // A text with half a surrogate pair cannot be written out to be read.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return true;
        }
    }
}
