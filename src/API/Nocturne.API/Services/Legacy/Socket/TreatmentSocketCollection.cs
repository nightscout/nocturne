using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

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
public sealed class TreatmentSocketCollection(
    ITreatmentService treatments, IDocumentProcessingService processing, ILogger<TreatmentSocketCollection> logger)
    : LegacySocketCollection<Treatment>
{
    /// <summary>How far apart upstream's similar match lets two treatments' times be.</summary>
    public const long SimilarWindowMills = 2000;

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
        treatment => treatment.HasSetDuration ? treatment.Duration : null,
    ];

    public override string Name => LegacySocketConditions.Treatments;

    protected override Treatment Prepare(Treatment record) => processing.ProcessTreatment(record);

    protected override void KeepSent(Treatment record, JsonElement sent) => UnreadDoseFields.KeepSent(record, sent);

    protected override Task OnUnreadAsync(string? id, JsonElement sent) =>
        id is null
            ? treatments.RecordUnreadUploadAsync(sent, NightscoutJsonBody.Options)
            : treatments.RecordUnreadChangeAsync(id, sent, NightscoutJsonBody.Options);

    /// <summary>
    /// Moves the treatment as <see cref="LegacyRetime"/> does on every path. A change that leaves no time
    /// is dated as <see cref="IDocumentProcessingService.ProcessTimestamp"/> dates it, as the v1 write does.
    /// </summary>
    protected override void Merge(
        Treatment record, IReadOnlyCollection<string> named, IReadOnlyCollection<string> unset, Action merge)
    {
        record.IsSentAsChange = true;
        LegacyRetime.Change(record, [.. named, .. unset], merge, processing);
        processing.SanitizeNamed(record, named);
        record.SettleEditedLength([.. named, .. unset]);
    }

    /// <summary><see cref="ProfileSwitchWriteScopeGuard"/> over the document and the treatment it is stored over.</summary>
    protected override bool Permits(
        IReadOnlyList<Treatment> stored, JsonObject? document, IReadOnlySet<string> writeScopes) =>
        Scope.Satisfies(writeScopes, Scope.TherapyReadWrite)
        || !(document is null ? stored : [Read(document), .. stored]).Any(EffectiveProfileSwitch.IsAnySwitch);

    /// <summary>
    /// <see cref="Permits"/>, and over the switch the document's ids name: <see cref="GetAsync"/> does not find
    /// one the caller's history clamp hides, and the create writes over it.
    /// </summary>
    public override async Task<bool> PermitsAddAsync(
        JsonObject document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken) =>
        Permits(document, writeScopes)
        && (Scope.Satisfies(writeScopes, Scope.TherapyReadWrite)
            || !await treatments.ReachesAProfileSwitchAsync(
                [Read(document)], [SentId(document) ?? IdOfContent(document)], create: true, cancellationToken));

    protected override Task<string> CurrentIdAsync(string id, CancellationToken cancellationToken) =>
        treatments.GetCurrentTreatmentIdAsync(id, cancellationToken);

    /// <remarks>Its own app can take back an upload that reads show nothing of, being another source's copy.</remarks>
    protected override async Task<IReadOnlyList<Treatment>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await treatments.GetWholeTreatmentToEditAsync(id, cancellationToken)
            ?? await treatments.GetUploadedTreatmentAsync(id, cancellationToken));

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
        catch (TreatmentBatchFailedException ex)
        {
            logger.LogError(ex, "Failed to store a batch of treatments");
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

    protected override Task TakeBackAsync(string id, CancellationToken cancellationToken) =>
        treatments.TakeBackTreatmentAsync(id, cancellationToken);

    protected override void SetId(Treatment record, string id) => record.Id = id;

    protected override bool NamesByContent => true;

    /// <remarks>Without an <c>NSCLIENT_ID</c> only the time tells a dose sent again from a new one like it.</remarks>
    protected override bool StillIs(Treatment held, Treatment record) =>
        TreatmentClientId.NsClientIdOf(record) is { } nsClientId && TreatmentClientId.NsClientIdOf(held) == nsClientId
        || held.Mills == record.Mills;

    protected override Task<bool> IsDeletedAsync(string id, CancellationToken cancellationToken) =>
        treatments.IsTreatmentDeletedByUserAsync(id, cancellationToken);

    /// <summary>
    /// The upload of its own app that the new one repeats, also where reads show another source's copy for it; else the
    /// stored treatment the new one has the same <c>NSCLIENT_ID</c> as, or else the same fallback
    /// key; else a similar one, whose time takes the new one's; else nothing when a treatment the user
    /// deleted matches either way, as the user's delete blocks it.
    /// </summary>
    protected override async Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        Treatment record, JsonObject document, CancellationToken cancellationToken)
    {
        if (record.Mills <= 0 || !RepresentableInstant.Holds(record.Mills))
            return null;

        if (TreatmentFallbackKey.OfTheApp(record, await treatments.GetUploadsAtAsync(record.Mills, cancellationToken))
                .FirstOrDefault(stored => EffectiveProfileSwitch.AreAlike(record, stored) && IsExactMatch(record, stored)) is { } own)
            return [Matched(own)];

        var window = (await treatments.GetTreatmentsByRangeAsync(
                record.Mills - SimilarWindowMills, record.Mills + SimilarWindowMills, cancellationToken))
            .Where(stored => EffectiveProfileSwitch.AreAlike(record, stored))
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
        processing.SanitizeNamed(moved, []);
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
                $"find[created_at][$gte]={Uri.EscapeDataString(IsoTimestamp.FromUnixMilliseconds(record.Mills - SimilarWindowMills))}",
                $"find[created_at][$lte]={Uri.EscapeDataString(IsoTimestamp.FromUnixMilliseconds(record.Mills + SimilarWindowMills))}",
                "find[isValid]=false"),
            Count = 1000,
        }, cancellationToken);

        foreach (var stored in deleted.Where(stored =>
                     EffectiveProfileSwitch.AreAlike(record, stored) && (IsExactMatch(record, stored) || IsSimilar(record, stored))))
        {
            if (stored.Id is { } id && await treatments.IsTreatmentDeletedByUserAsync(id, cancellationToken))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Upstream's exact match: the same <c>NSCLIENT_ID</c> when the new treatment has one, else
    /// <see cref="TreatmentFallbackKey"/> without amounts, as the socket's <c>dbAdd</c> does not use
    /// them: a re-send after a lost reply may carry an edited amount.
    /// </summary>
    private static bool IsExactMatch(Treatment record, Treatment stored) =>
        TreatmentClientId.NsClientIdOf(record) is { } nsClientId
            ? TreatmentClientId.NsClientIdOf(stored) == nsClientId
            : TreatmentFallbackKey.Matches(record, stored, withAmounts: false);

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

}
