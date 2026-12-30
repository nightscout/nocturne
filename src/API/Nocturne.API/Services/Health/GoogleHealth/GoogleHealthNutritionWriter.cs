using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Foods;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Health;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Health.GoogleHealth;

/// <summary>
/// Stores Google Health nutrition logs. Each log is a connector food entry, which keeps every nutrient
/// Google sent. By default an entry is offered as a match to the carb entries a pump or loop recorded,
/// as a MyFitnessPal entry is. With <see cref="GoogleHealthOptions.NutritionAsCarbs"/> each entry is the
/// one food line of a carb intake this writer owns (<see cref="FoodLogCarbs"/>), at the time it was eaten,
/// which counts toward carbs on board.
/// </summary>
/// <remarks>
/// <para>
/// One intake per log keeps each log's carbs at the time it was eaten: a later log never moves carbs
/// already on board, and a meal grouping lives on the entries (their meal name), not on the intake.
/// </para>
/// <para>
/// Google owns an intake's carbs, fat, protein and time, and the food line written for its entry. A
/// re-read writes a field only when Google's value for it changed since the last read, so a person's edit
/// holds until the log is edited in Google. The person owns everything else: the bolus it is attributed
/// to, its absorption time, notes and any food line they add.
/// </para>
/// <para>
/// An entry a person linked by hand to a live carb intake this writer does not own keeps that link in
/// either form. Removing an intake removes only this writer's row: a copy another source recorded, which
/// deduplication linked to it, is promoted in its place.
/// </para>
/// <para>
/// A loop reads only the intakes of logs that reached Nocturne as they were eaten, within
/// <see cref="RealTimeWithin"/> of their time on their first import (<see cref="FoodLogCarbs"/>), and only while
/// <see cref="GoogleHealthOptions.NutritionToLoops"/> is on: a loop that also records the meal's carbs would
/// otherwise count them twice, as the two rarely match closely enough to be linked as one. Once such an
/// intake no longer holds what Google first sent, because the log changed in Google or a person edited the
/// intake, it is deleted, which a loop that read it takes as a removal, and a held intake carries on in its
/// place. A log deleted in Google deletes its intake, so no loop keeps carbs Google no longer has.
/// </para>
/// </remarks>
public sealed class GoogleHealthNutritionWriter(
    IConnectorFoodEntryRepository entries,
    IConnectorFoodEntryService entryService,
    IMealMatchingService mealMatching,
    ICarbIntakeRepository carbIntakes,
    ITreatmentFoodRepository treatmentFoods,
    ITenantOwnerResolver owners,
    ITenantAccessor tenant,
    IAuditContext auditContext,
    TimeProvider time,
    ILogger<GoogleHealthNutritionWriter> logger,
    ServedFoodNames? foodNames = null)
{
    public const string Source = DataSources.GoogleHealthConnector;

    /// <summary>
    /// How far from the time a log was eaten its first import may be for a loop to read its carbs: two of
    /// the connector's 15-minute sync intervals, so a log made at the meal reaches a loop even when Google
    /// takes some minutes to hold it and one sync starts just before it does.
    /// </summary>
    internal static readonly TimeSpan RealTimeWithin = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How far ahead of the server's clock a log's time may be and still count as eaten: the skew between
    /// a phone's clock and the server's. A log dated further ahead is a meal planned, not eaten.
    /// </summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    private readonly FoodLogCarbHolds holds = new(carbIntakes, auditContext);

    private const string Label = "Google Health";
    private const int CarbIntakePageSize = 500;

    /// <summary>
    /// Stores one page of logs in the form <paramref name="asCarbs"/> names; with <paramref name="toLoops"/>, a log
    /// imported as it was eaten reaches loops.
    /// </summary>
    public async Task WriteAsync(
        IReadOnlyCollection<GoogleHealthNutritionLog> logs, bool asCarbs, bool toLoops, WriteOrigin origin,
        CancellationToken ct)
    {
        if (logs.Count == 0) return;
        var byKey = logs
            .GroupBy(GoogleHealthClient.NutritionKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var imports = byKey.Select(pair => ToImport(pair.Key, pair.Value)).ToList();

        using var system = SystemAuditScope.Push(auditContext);
        if (!asCarbs)
        {
            // A backfill raises no notifications; its entries still appear as suggestions.
            var subject = origin == WriteOrigin.Live ? await SubjectAsync(ct) : null;
            await entryService.ImportAsync(subject, imports, ct);
            return;
        }

        var before = (await entries.GetBySourceExternalIdsAsync(Source, [.. byKey.Keys], ct))
            .ToDictionary(entry => entry.ExternalEntryId, StringComparer.Ordinal);
        Task<ConnectorFoodEntryUpsert> StoreAsync() => entries.UpsertAsync(imports, ct);
        var stored = (await (foodNames?.AnnouncingFoodsAsync(StoreAsync, ct) ?? StoreAsync())).Entries;
        var linked = await LinkedIntakesAsync(stored, ct);
        var withdrawn = new List<Guid>();
        foreach (var entry in stored.Where(entry => entry.Status != ConnectorFoodEntryStatus.Deleted))
        {
            var log = byKey[entry.ExternalEntryId];
            var prior = before.GetValueOrDefault(entry.ExternalEntryId);
            if (LinkedIntake(entry, linked) is { } intake)
            {
                if (!WrittenFor(entry, intake))
                {
                    if (!await UnlinkedWhileUnknownAsync(intake, prior, ct))
                        continue;
                }
                else
                {
                    if (entry.Carbs is null)
                        await ReleaseAsync(intake, entry, origin, ct);
                    else
                        await UpdateAsync(intake, prior, entry, log, origin, ct);
                    continue;
                }
            }

            if (await CreateAsync(entry, prior, log, toLoops, origin, ct) && entry.Status == ConnectorFoodEntryStatus.Pending)
                withdrawn.Add(entry.Id);
        }

        await WithdrawSuggestionsAsync(withdrawn, ct);
    }

    /// <summary>
    /// Withdraws the entries consumed in <c>[from, to)</c> that Google no longer has. A pending entry, or
    /// the food line of a carb intake this writer owns, is withdrawn and that intake removed; one a person
    /// dismissed or linked to another carb intake stays, as they acted on it.
    /// </summary>
    public async Task ReconcileAsync(
        DateTimeOffset from, DateTimeOffset to, IReadOnlySet<string> present, CancellationToken ct)
    {
        var missing = (await entries.GetBySourceConsumedInAsync(Source, from, to, ct))
            .Where(entry => !present.Contains(entry.ExternalEntryId))
            .ToList();
        if (missing.Count == 0) return;

        using var system = SystemAuditScope.Push(auditContext);
        var linked = await LinkedIntakesAsync(missing, ct);
        var removed = missing
            .Where(entry => entry.Status switch
            {
                ConnectorFoodEntryStatus.Pending => true,
                ConnectorFoodEntryStatus.Matched => LinkedIntake(entry, linked) is not { } intake || WrittenFor(entry, intake),
                _ => false,
            })
            .ToList();
        if (removed.Count == 0) return;

        await entries.SetResolutionAsync(
            removed.Select(entry => entry.Id).ToList(), ConnectorFoodEntryStatus.Deleted, null, ct);
        var owned = removed
            .Select(entry => LinkedIntake(entry, linked) is { } intake && WrittenFor(entry, intake) ? intake : null)
            .OfType<CarbIntake>()
            .ToList();
        await RemoveIntakesAsync(owned, removed, WriteOrigin.Live, ct);
        await WithdrawSuggestionsAsync(
            removed.Where(entry => entry.Status == ConnectorFoodEntryStatus.Pending).Select(entry => entry.Id).ToList(), ct);
        logger.LogInformation("Withdrew {Count} Google Health food entries Google no longer has", removed.Count);
    }

    /// <summary>
    /// Puts every stored entry into the form <paramref name="asCarbs"/> names. Leaving carbs removes the
    /// carb intakes this writer owns and returns their entries to pending, so nothing is counted twice.
    /// Entering carbs is done by the next sync of the history, which links each entry it reads.
    /// </summary>
    /// <remarks>
    /// The intakes are deleted as the system, so the deletes do not keep a later switch back to carbs from
    /// writing them again (<see cref="CreateAsync"/>); one summary row then records the removal for the
    /// person who switched.
    /// </remarks>
    public async Task SwitchAsync(bool asCarbs, CancellationToken ct)
    {
        if (asCarbs) return;
        int removed;
        using (SystemAuditScope.Push(auditContext))
            removed = await RemoveCarbIntakesAsync(releaseEntries: true, ct);
        await carbIntakes.RecordRemovalAsync(removed, $"data_source={Source};nutrition_as_carbs=off", ct);
    }

    /// <summary>
    /// Replaces every intake loops read with a held copy (<see cref="FoodLogCarbHolds"/>), for a person who
    /// stopped sending Google Health meals to their loop: the served rows are deleted, which a loop that read
    /// them takes as a removal, and the copies go on counting in Nocturne. One summary row records it for the
    /// person.
    /// </summary>
    /// <returns>How many intakes were held.</returns>
    public async Task<int> HoldServedAsync(CancellationToken ct)
    {
        var total = await HoldAllServedAsync(ct);
        await carbIntakes.RecordRemovalAsync(total, $"data_source={Source};nutrition_to_loops=off", ct);
        return total;
    }

    /// <summary>
    /// Removes what the saved form does not own: every intake this writer wrote without <paramref name="asCarbs"/>,
    /// every one loops read without <paramref name="toLoops"/>. A sync or a save in another process can write
    /// in the form it read before a save changed it; this runs after each, as the system, and reads one row
    /// when nothing is left to do.
    /// </summary>
    public async Task EnforceFormAsync(bool asCarbs, bool toLoops, CancellationToken ct)
    {
        using var system = SystemAuditScope.Push(auditContext);
        if (!asCarbs)
        {
            if ((await carbIntakes.GetWrittenByAsync(Source, FoodLogCarbs.SyncIdentifierPrefix, 1, ct)).Count > 0)
                await RemoveCarbIntakesAsync(releaseEntries: true, ct);
        }
        else if (!toLoops)
            await HoldAllServedAsync(ct);
    }

    /// <summary>Replaces every intake loops read with a held copy; how many there were.</summary>
    private async Task<int> HoldAllServedAsync(CancellationToken ct)
    {
        var total = 0;
        var seen = new HashSet<Guid>();
        while (true)
        {
            var page = await carbIntakes.GetWrittenByAsync(
                Source, FoodLogCarbs.SyncIdentifierPrefix, FoodLogCarbs.LiveSuffix, CarbIntakePageSize, ct);
            // A row the hold could not delete comes back on the next page; stop rather than read it again.
            if (!page.Any(intake => seen.Add(intake.Id))) break;
            foreach (var served in page)
            {
                if (await holds.HoldAsync(served, FoodLogCarbHolds.CopyOf(served), WriteOrigin.Live, ct) is not null)
                    total++;
            }
        }

        return total;
    }

    /// <summary>
    /// Erases every entry and every carb intake this writer stored, for a disconnect.
    /// </summary>
    public async Task PurgeAsync(CancellationToken ct)
    {
        using var system = SystemAuditScope.Push(auditContext);
        await RemoveCarbIntakesAsync(releaseEntries: false, ct);
        await entryService.PurgeSourceAsync(await SubjectAsync(ct), Source, keepOut: false, cancellationToken: ct);
    }

    /// <summary>
    /// Erases every entry, for a person's delete of the connector's data. Keeping them out leaves a
    /// block per entry; the carb intakes go with the source purge of the record tables.
    /// </summary>
    public async Task<int> DeleteAsync(bool allowReimport, CancellationToken ct) =>
        await entryService.PurgeSourceAsync(await SubjectAsync(ct), Source, keepOut: !allowReimport, cancellationToken: ct);

    public Task<ConnectorFoodEntryStats?> DescribeAsync(DateTime? since, DateTime last24Hours, CancellationToken ct) =>
        entries.DescribeSourceAsync(Source, since, last24Hours, ct);

    /// <summary>
    /// Removes the carb intakes this writer owns a page at a time, each page in one statement. With
    /// <paramref name="releaseEntries"/> their entries return to pending, and so does an entry still
    /// matched to a carb intake that is gone, which no intake counts.
    /// </summary>
    /// <returns>How many intakes were removed.</returns>
    private async Task<int> RemoveCarbIntakesAsync(bool releaseEntries, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var page = await carbIntakes.GetWrittenByAsync(Source, FoodLogCarbs.SyncIdentifierPrefix, CarbIntakePageSize, ct);
            if (page.Count == 0) break;
            var members = (await entries.GetMatchedToAsync([.. page.Select(intake => intake.Id)], ct))
                .Where(entry => entry.ConnectorSource == Source)
                .ToList();
            var removed = await RemoveIntakesAsync(page, members, WriteOrigin.Live, ct);
            if (removed == 0) break;
            total += removed;
            if (releaseEntries)
                await entries.SetResolutionAsync(
                    members.Select(entry => entry.Id).ToList(), ConnectorFoodEntryStatus.Pending, null, ct);
        }

        if (!releaseEntries) return total;
        var matched = (await entries.GetBySourceConsumedInAsync(Source, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, ct))
            .Where(entry => entry.Status == ConnectorFoodEntryStatus.Matched)
            .ToList();
        var live = await LinkedIntakesAsync(matched, ct);
        await entries.SetResolutionAsync(
            matched.Where(entry => LinkedIntake(entry, live) is null).Select(entry => entry.Id).ToList(),
            ConnectorFoodEntryStatus.Pending, null, ct);
        return total;
    }

    /// <summary>Removes <paramref name="intakes"/> and the food lines this writer wrote on them for <paramref name="members"/>.</summary>
    private async Task<int> RemoveIntakesAsync(
        IReadOnlyCollection<CarbIntake> intakes, IEnumerable<ConnectorFoodEntry> members, WriteOrigin origin, CancellationToken ct)
    {
        if (intakes.Count == 0) return 0;
        var ids = intakes.Select(intake => intake.Id).ToHashSet();
        foreach (var member in members.Where(entry => entry.MatchedCarbIntakeId is { } id && ids.Contains(id)))
            await treatmentFoods.DeleteAsync(member.Id, ct);
        return await carbIntakes.DeleteWrittenAsync(Source, ids, origin, ct);
    }

    /// <summary>
    /// Writes the carb intake of an entry not linked to a live one, unless a person deleted it in either
    /// form: a served intake a person deleted would otherwise come back held, under a key their delete never
    /// held. A live intake already stored under the entry's key, which an interrupted switch can leave, is
    /// linked and updated as any other.
    /// </summary>
    /// <returns>Whether the entry is now linked to an intake of its own.</returns>
    private async Task<bool> CreateAsync(
        ConnectorFoodEntry entry, ConnectorFoodEntry? prior, GoogleHealthNutritionLog log, bool toLoops, WriteOrigin origin,
        CancellationToken ct)
    {
        if ((await carbIntakes.GetWrittenByAsync(Source, FoodLogCarbs.KeyOf(entry.Id), 1, ct)).FirstOrDefault() is { } kept)
        {
            if (entry.Carbs is null)
            {
                await ReleaseAsync(kept, entry, origin, ct);
                return false;
            }

            await entries.SetResolutionAsync([entry.Id], ConnectorFoodEntryStatus.Matched, kept.Id, ct);
            await UpdateAsync(kept, prior, entry, log, origin, ct);
            return true;
        }

        if (entry.Carbs is not > 0)
            return false;

        // After a purge an entry with another amount waits for a match while the meal it was linked to still has it.
        if ((await entries.GetLinkedCarbIntakesAsync(Source, [entry.ExternalEntryId], ct)).Count > 0)
            return false;

        if (await carbIntakes.IsRecreationBlockedAsync(Source, FoodLogCarbs.Live(entry.Id), ct) ||
            await carbIntakes.IsRecreationBlockedAsync(Source, FoodLogCarbs.Held(entry.Id), ct))
        {
            logger.LogDebug("Skipping a Google Health food entry whose carb entry a person deleted");
            return false;
        }

        CarbIntake created;
        try
        {
            created = (await carbIntakes.UpsertAsync(new CarbIntake
            {
                Timestamp = entry.ConsumedAt.UtcDateTime,
                UtcOffset = log.UtcOffsetMinutes,
                Carbs = (double)entry.Carbs.Value,
                FatGrams = (double?)entry.Fat,
                ProteinGrams = (double?)entry.Protein,
                Device = Label,
                App = Label,
                DataSource = Source,
                SyncIdentifier = toLoops && RealTime(entry, prior, origin) ? FoodLogCarbs.Live(entry.Id) : FoodLogCarbs.Held(entry.Id),
            }, origin, ct)).Record;
        }
        catch (RecreationBlockedException)
        {
            logger.LogDebug("Skipping a Google Health food entry whose carb entry a person deleted");
            return false;
        }

        await entries.SetResolutionAsync([entry.Id], ConnectorFoodEntryStatus.Matched, created.Id, ct);
        await WriteLineAsync(created.Id, entry.Id, origin, async () =>
        {
            await treatmentFoods.DeleteAsync(entry.Id, ct);
            await treatmentFoods.CreateManyAsync([LineFor(entry, created.Id)], ct);
        }, ct);
        return true;
    }

    /// <summary>
    /// Whether a person linked <paramref name="prior"/>, with its carbs unknown, to <paramref name="intake"/> and took
    /// it off again, so no intake counts the carbs that become known.
    /// </summary>
    private async Task<bool> UnlinkedWhileUnknownAsync(CarbIntake intake, ConnectorFoodEntry? prior, CancellationToken ct) =>
        prior is { Carbs: null }
        && (await treatmentFoods.GetByCarbIntakeIdAsync(intake.Id, ct)).All(line => line.Id != prior.Id);

    /// <summary>Removes the intake of a log that lost its carbs value in Google, whose entry then waits for a match.</summary>
    private async Task ReleaseAsync(CarbIntake intake, ConnectorFoodEntry entry, WriteOrigin origin, CancellationToken ct)
    {
        await RemoveIntakesAsync([intake], [entry], origin, ct);
        await entries.SetResolutionAsync([entry.Id], ConnectorFoodEntryStatus.Pending, null, ct);
    }

    /// <summary>
    /// Whether a log's carbs reach a loop: its first import, live, within <see cref="RealTimeWithin"/> after the
    /// time it was eaten and not more than <see cref="ClockSkew"/> before it. An entry stored before, in either
    /// form, was not imported as it was eaten.
    /// </summary>
    private bool RealTime(ConnectorFoodEntry entry, ConnectorFoodEntry? prior, WriteOrigin origin)
    {
        var age = time.GetUtcNow() - entry.ConsumedAt;
        return origin == WriteOrigin.Live && prior is null && age >= -ClockSkew && age <= RealTimeWithin;
    }

    /// <summary>
    /// Writes onto <paramref name="intake"/> each field Google changed since <paramref name="prior"/>, the
    /// entry as last read, and the food line written for the entry when that line is still there. An intake
    /// a loop reads that no longer holds what Google sent is replaced by a held one.
    /// </summary>
    private async Task UpdateAsync(
        CarbIntake intake, ConnectorFoodEntry? prior, ConnectorFoodEntry entry, GoogleHealthNutritionLog log,
        WriteOrigin origin, CancellationToken ct)
    {
        if (intake.SyncIdentifier?.EndsWith(FoodLogCarbs.LiveSuffix, StringComparison.Ordinal) == true &&
            (ChangedInGoogle(prior, entry) || !Holds(intake, prior ?? entry)))
        {
            await HoldAsync(intake, prior, entry, log, origin, ct);
            return;
        }

        if (ApplyGoogleChanges(intake, prior, entry, log))
            await carbIntakes.UpdateAsync(intake.Id, intake, origin, ct);
        if (LineChanged(prior, entry))
            await WriteLineAsync(intake.Id, entry.Id, origin, () => treatmentFoods.UpdateAsync(LineFor(entry, intake.Id), ct), ct);
    }

    /// <summary>
    /// Deletes an intake a loop reads and stores in its place a held copy with Google's changes, its food
    /// lines and the entry's link. When an edit held it first, the changes are written onto that copy.
    /// </summary>
    private async Task HoldAsync(
        CarbIntake live, ConnectorFoodEntry? prior, ConnectorFoodEntry entry, GoogleHealthNutritionLog log,
        WriteOrigin origin, CancellationToken ct)
    {
        var held = FoodLogCarbHolds.CopyOf(live);
        ApplyGoogleChanges(held, prior, entry, log);
        if (await holds.HoldAsync(live, held, origin, ct) is not { } stored)
        {
            var overtaking = await carbIntakes.GetWrittenByAsync(Source, FoodLogCarbs.Held(entry.Id), 1, ct);
            if (overtaking is [var other])
                await UpdateAsync(other, prior, entry, log, origin, ct);
            else
                logger.LogDebug("Skipping a Google Health food entry whose carb entry a person deleted");
            return;
        }

        if (LineChanged(prior, entry))
            await WriteLineAsync(stored.Id, entry.Id, origin, () => treatmentFoods.UpdateAsync(LineFor(entry, stored.Id), ct), ct);
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the food line of the entry <paramref name="entryId"/> on
    /// <paramref name="intakeId"/> after the carbs clients were told of, and tells them of its food. As of the carbs, they
    /// are told nothing of a backfill.
    /// </summary>
    private Task WriteLineAsync(Guid intakeId, Guid entryId, WriteOrigin origin, Func<Task> write, CancellationToken ct) =>
        foodNames is null || origin != WriteOrigin.Live ? write() : foodNames.AnnouncingLineAsync(intakeId, entryId, write, ct);

    /// <summary>Sets each field of <paramref name="intake"/> Google changed since <paramref name="prior"/>; whether any was.</summary>
    private static bool ApplyGoogleChanges(
        CarbIntake intake, ConnectorFoodEntry? prior, ConnectorFoodEntry entry, GoogleHealthNutritionLog log)
    {
        var changed = false;
        if (prior is null || prior.Carbs != entry.Carbs)
            (intake.Carbs, changed) = ((double)(entry.Carbs ?? 0), true);
        if (prior is null || prior.Fat != entry.Fat)
            (intake.FatGrams, changed) = ((double?)entry.Fat, true);
        if (prior is null || prior.Protein != entry.Protein)
            (intake.ProteinGrams, changed) = ((double?)entry.Protein, true);
        if (prior is null || prior.ConsumedAt != entry.ConsumedAt)
            (intake.Timestamp, intake.UtcOffset, changed) = (entry.ConsumedAt.UtcDateTime, log.UtcOffsetMinutes, true);
        return changed;
    }

    /// <summary>Whether Google changed a field it owns on the intake since <paramref name="prior"/>.</summary>
    private static bool ChangedInGoogle(ConnectorFoodEntry? prior, ConnectorFoodEntry entry) =>
        prior is not null &&
        (prior.Carbs != entry.Carbs || prior.Fat != entry.Fat || prior.Protein != entry.Protein || prior.ConsumedAt != entry.ConsumedAt);

    /// <summary>Whether <paramref name="intake"/> still holds the carbs, fat, protein and time of <paramref name="sent"/>.</summary>
    private static bool Holds(CarbIntake intake, ConnectorFoodEntry sent) =>
        intake.Carbs == (double)(sent.Carbs ?? 0) &&
        intake.FatGrams == (double?)sent.Fat &&
        intake.ProteinGrams == (double?)sent.Protein &&
        intake.Timestamp == sent.ConsumedAt.UtcDateTime;

    private static bool LineChanged(ConnectorFoodEntry? prior, ConnectorFoodEntry entry) =>
        prior is null || prior.Carbs != entry.Carbs || prior.Fat != entry.Fat || prior.Protein != entry.Protein ||
        prior.Servings != entry.Servings || prior.FoodId != entry.FoodId || prior.FoodName != entry.FoodName || prior.MealName != entry.MealName;

    /// <summary>The food line written for <paramref name="entry"/>, under the entry's id, so a re-read finds it.</summary>
    private static TreatmentFood LineFor(ConnectorFoodEntry entry, Guid carbIntakeId) => new()
    {
        Id = entry.Id,
        CarbIntakeId = carbIntakeId,
        FoodId = entry.FoodId,
        Portions = entry.Servings,
        Carbs = entry.Carbs ?? 0,
        CarbsUnknown = entry.Carbs is null,
        TimeOffsetMinutes = 0,
        Note = entry.FoodId is null ? entry.FoodName : null,
        FoodName = entry.FoodName ?? entry.MealName,
        CarbsPerPortion = entry.Servings > 0 ? entry.Carbs / entry.Servings : null,
        FatPerPortion = entry.Servings > 0 ? entry.Fat / entry.Servings : null,
        ProteinPerPortion = entry.Servings > 0 ? entry.Protein / entry.Servings : null,
    };

    /// <summary>Whether this writer wrote <paramref name="intake"/> for <paramref name="entry"/>, not for another log.</summary>
    private static bool WrittenFor(ConnectorFoodEntry entry, CarbIntake intake) =>
        intake.DataSource == Source &&
        intake.SyncIdentifier?.StartsWith(FoodLogCarbs.KeyOf(entry.Id), StringComparison.Ordinal) == true;

    /// <summary>The live carb intakes the matched entries among <paramref name="stored"/> are linked to, duplicates included.</summary>
    private async Task<Dictionary<Guid, CarbIntake>> LinkedIntakesAsync(IEnumerable<ConnectorFoodEntry> stored, CancellationToken ct)
    {
        var ids = stored
            .Where(entry => entry.Status == ConnectorFoodEntryStatus.Matched)
            .Select(entry => entry.MatchedCarbIntakeId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        if (ids.Count == 0) return [];
        return (await carbIntakes.GetByIdsAsync(ids, ct)).ToDictionary(intake => intake.Id);
    }

    /// <summary>The live carb intake a matched entry is linked to; null for any other entry, or one whose intake is gone.</summary>
    private static CarbIntake? LinkedIntake(ConnectorFoodEntry entry, IReadOnlyDictionary<Guid, CarbIntake> linked) =>
        entry.Status == ConnectorFoodEntryStatus.Matched && entry.MatchedCarbIntakeId is { } id &&
        linked.TryGetValue(id, out var intake)
            ? intake
            : null;

    private async Task WithdrawSuggestionsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0 || await SubjectAsync(ct) is not { } subject) return;
        foreach (var id in entryIds)
            await mealMatching.WithdrawSuggestionAsync(subject, id, ct);
    }

    private Task<string?> SubjectAsync(CancellationToken ct) =>
        owners.GetOwnerSubjectIdAsync(tenant.TenantId, ct);

    internal static ConnectorFoodEntryImport ToImport(string key, GoogleHealthNutritionLog log)
    {
        var consumed = DateTimeOffset.FromUnixTimeMilliseconds(log.StartMills)
            .ToOffset(ValueLimits.UtcOffsetOf(log.UtcOffsetMinutes));
        var servings = log.ServingAmount is > 0 ? log.ServingAmount.Value : 1m;
        var energy = log.EnergyKcal * NutritionConstants.KilojoulesPerKilocalorieDecimal;
        var foodId = FoodExternalId(log);
        return new ConnectorFoodEntryImport
        {
            ConnectorSource = Source,
            ExternalEntryId = key,
            ExternalFoodId = foodId ?? string.Empty,
            ConsumedAt = consumed,
            MealName = MealName(log.MealType),
            Carbs = log.CarbsGrams,
            Protein = log.ProteinGrams,
            Fat = log.FatGrams,
            Energy = energy,
            Fiber = log.FiberGrams,
            Nutrients = log.Nutrients.Count > 0 ? log.Nutrients : null,
            Servings = servings,
            ServingDescription = ServingDescription(log),
            Food = foodId is null
                ? null
                : new ConnectorFoodImport
                {
                    ExternalId = foodId,
                    Name = ColumnText.Fit(log.FoodName, ColumnLengths.Food.Name),
                    Carbs = log.CarbsGrams / servings,
                    Protein = log.ProteinGrams / servings,
                    Fat = log.FatGrams / servings,
                    Energy = energy / servings,
                    Portion = 1,
                    Unit = log.ServingUnit,
                },
        };
    }

    /// <summary>
    /// The catalog food a log names: the identified food Google refers to, or a food logged by name,
    /// which is one food per name. Null for a log with neither.
    /// </summary>
    private static string? FoodExternalId(GoogleHealthNutritionLog log)
    {
        if (log.FoodResource is { Length: > 0 and <= ColumnLengths.ConnectorFoodEntry.ExternalFoodId } resource)
            return resource;
        var name = log.FoodResource ?? log.FoodName.Trim().ToLowerInvariant();
        return name.Length == 0
            ? null
            : "name:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }

    private static string? ServingDescription(GoogleHealthNutritionLog log)
    {
        var amount = log.ServingAmount?.ToString("0.###", CultureInfo.InvariantCulture);
        var description = (amount, log.ServingUnit) switch
        {
            (null, null) => null,
            (null, { } unit) => unit,
            ({ } value, null) => value,
            ({ } value, { } unit) => $"{value} {unit}",
        };
        return description is null ? null : ColumnText.Fit(description, ColumnLengths.ConnectorFoodEntry.ServingDescription);
    }

    /// <summary>The meal name an entry is stored with, from Google's meal type; empty when Google named none.</summary>
    private static string MealName(string? mealType) => mealType switch
    {
        null => string.Empty,
        "BEFORE_BREAKFAST" => "Before breakfast",
        "BREAKFAST" => "Breakfast",
        "BEFORE_LUNCH" => "Before lunch",
        "LUNCH" => "Lunch",
        "BEFORE_DINNER" => "Before dinner",
        "DINNER" => "Dinner",
        "AFTER_DINNER" => "After dinner",
        "SNACK" => "Snack",
        "ANYTIME" => "Anytime",
        _ => ColumnText.Fit(mealType, ColumnLengths.ConnectorFoodEntry.MealName),
    };
}
