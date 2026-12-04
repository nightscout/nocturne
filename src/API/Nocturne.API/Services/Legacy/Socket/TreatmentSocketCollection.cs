using System.Globalization;
using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// The <c>treatments</c> collection, deduplicated as upstream's socket <c>dbAdd</c> deduplicates it
/// (<c>processSingleDbAdd</c> and <c>lib/server/treatment-fallback-key.js</c>).
/// </summary>
/// <remarks>
/// Every match is read from the treatments within <see cref="SimilarWindowMills"/> of the new one's
/// time. Upstream finds an <c>NSCLIENT_ID</c> anywhere in the collection; a re-send carries the
/// document it sent, so its time is the stored one's.
/// </remarks>
public sealed class TreatmentSocketCollection(ITreatmentService treatments, IDocumentProcessingService processing)
    : LegacySocketCollection<Treatment>
{
    /// <summary>How far apart upstream's similar match lets two treatments' times be.</summary>
    public const long SimilarWindowMills = 2000;

    /// <summary>The fields upstream's fallback key takes as a client's own name for its record.</summary>
    private static readonly Func<Treatment, string?>[] ClientIds =
    [
        treatment => treatment.SyncIdentifier,
        TreatmentClientId.Of,
        treatment => KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), "uuid"),
        TreatmentClientId.NsClientIdOf,
    ];

    /// <summary>
    /// The amounts upstream's similar match compares when the new treatment gives them. A duration
    /// counts only when one was set, since <see cref="Treatment.Duration"/> derives one otherwise.
    /// </summary>
    private static readonly Func<Treatment, double?>[] Amounts =
    [
        treatment => treatment.Insulin,
        treatment => treatment.Carbs,
        treatment => treatment.Percent,
        treatment => treatment.Absolute,
        treatment => treatment.HasSetDuration ? treatment.DurationOnWire : null,
    ];

    public override string Name => LegacySocketConditions.Treatments;

    protected override Treatment Read(JsonObject document) => processing.ProcessTreatment(base.Read(document));

    protected override Task<Treatment?> GetAsync(string id, CancellationToken cancellationToken) =>
        treatments.GetTreatmentByIdAsync(id, cancellationToken);

    protected override async Task<IReadOnlyList<Treatment>> CreateAsync(
        Treatment record, CancellationToken cancellationToken)
    {
        try
        {
            return Stored(await treatments.CreateTreatmentsAsync([record], cancellationToken: cancellationToken));
        }
        catch (TreatmentRefusedException)
        {
            return [];
        }
        catch (TreatmentBatchFailedException)
        {
            return [];
        }
    }

    /// <summary>
    /// Saved as sent, as upstream's <c>$set</c> saves it: the socket's <c>dbAdd</c> stores a meal with a
    /// <c>preBolus</c> whole, so its update does not split it as the v1 PUT does.
    /// </summary>
    protected override async Task<bool> UpdateAsync(string id, Treatment record, CancellationToken cancellationToken)
    {
        try
        {
            await treatments.UpdateTreatmentAsync(id, record, cancellationToken);
            return true;
        }
        catch (TreatmentRefusedException)
        {
            return false;
        }
    }

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        treatments.DeleteTreatmentAsync(id, cancellationToken);

    protected override void SetId(Treatment record, string id) => record.Id = id;

    /// <summary>
    /// The stored treatment the new one has the same <c>NSCLIENT_ID</c> as, or else the same fallback
    /// key; else a similar one, whose time takes the new one's; else nothing when a treatment the user
    /// deleted matches either way, as the user's delete blocks it.
    /// </summary>
    protected override async Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        Treatment record, JsonObject document, CancellationToken cancellationToken)
    {
        if (record.Mills <= 0)
            return null;

        var window = (await treatments.GetTreatmentsByRangeAsync(
                record.Mills - SimilarWindowMills, record.Mills + SimilarWindowMills, cancellationToken))
            .OrderBy(stored => stored.Mills)
            .ToList();

        if (window.FirstOrDefault(stored => IsExactMatch(record, stored)) is { } exact)
            return [Matched(exact)];

        if (window.FirstOrDefault(stored => IsSimilar(record, stored)) is { } similar)
            return [Matched(await TakeTimeAsync(similar, record, cancellationToken))];

        return await MatchesUserDeleteAsync(record, cancellationToken) ? [] : null;
    }

    private async Task<Treatment> TakeTimeAsync(Treatment similar, Treatment record, CancellationToken cancellationToken)
    {
        if (similar.Mills == record.Mills || similar.Id is not { } id)
            return similar;

        var moved = similar.ShallowCopy();
        moved.Created_at = record.Created_at;
        moved.Mills = record.Mills;
        try
        {
            return await treatments.UpdateTreatmentAsync(id, moved, cancellationToken) ?? similar;
        }
        catch (TreatmentRefusedException)
        {
            return similar;
        }
    }

    private async Task<bool> MatchesUserDeleteAsync(Treatment record, CancellationToken cancellationToken)
    {
        var deleted = await treatments.QueryTreatmentsAsync(new TreatmentQuery
        {
            Find = string.Join('&',
                $"find[created_at][$gte]={Iso(record.Mills - SimilarWindowMills)}",
                $"find[created_at][$lte]={Iso(record.Mills + SimilarWindowMills)}",
                "find[isValid]=false"),
            Count = 1000,
        }, cancellationToken);

        foreach (var stored in deleted.Where(stored => IsExactMatch(record, stored) || IsSimilar(record, stored)))
        {
            if (stored.Id is { } id && await treatments.IsTreatmentDeletedByUserAsync(id, cancellationToken))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Upstream's exact match: the same <c>NSCLIENT_ID</c> when the new treatment has one, else its
    /// fallback key, the same time and event type with the same client ids. A treatment that names
    /// none matches only one that names none either.
    /// </summary>
    /// <remarks>
    /// The fallback key also wants no <c>identifier</c> on a treatment that names none, but every
    /// treatment Nocturne serves carries its <c>_id</c> as its <c>identifier</c>, so it is not read.
    /// Upstream compares <c>created_at</c> as stored text; Nocturne stores the time, so two spellings of
    /// one instant match here where upstream would store both.
    /// </remarks>
    private static bool IsExactMatch(Treatment record, Treatment stored)
    {
        if (TreatmentClientId.NsClientIdOf(record) is { } nsClientId)
            return TreatmentClientId.NsClientIdOf(stored) == nsClientId;

        if (stored.Mills != record.Mills || stored.EventType != record.EventType)
            return false;

        var sent = ClientIds.Select(id => id(record)).ToList();
        return sent.Any(Present)
            ? ClientIds.Zip(sent).All(pair => !Present(pair.Second) || pair.First(stored) == pair.Second)
            : ClientIds.All(id => !Present(id(stored)));
    }

    /// <summary>
    /// Upstream's similar match: within <see cref="SimilarWindowMills"/>, the same event type, each
    /// amount the new treatment gives, and its <c>NSCLIENT_ID</c> when it has one.
    /// </summary>
    private static bool IsSimilar(Treatment record, Treatment stored) =>
        Math.Abs(stored.Mills - record.Mills) <= SimilarWindowMills
        && stored.EventType == record.EventType
        && Amounts.All(amount => amount(record) is not (> 0 or < 0) || amount(stored) == amount(record))
        && (TreatmentClientId.NsClientIdOf(record) is not { } nsClientId
            || TreatmentClientId.NsClientIdOf(stored) == nsClientId);

    private static bool Present(string? value) => !string.IsNullOrEmpty(value);

    private static string Iso(long mills) =>
        Uri.EscapeDataString(DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime
            .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
}
