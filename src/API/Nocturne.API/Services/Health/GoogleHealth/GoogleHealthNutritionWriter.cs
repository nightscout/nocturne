using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Nocturne.API.Services.Audit;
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
/// as a MyFitnessPal entry is. With <see cref="GoogleHealthOptions.NutritionAsCarbs"/> the entries of one
/// meal type on one local day are the food lines of one carb intake this writer owns, keyed by that meal
/// and day, which counts toward carbs on board.
/// </summary>
/// <remarks>
/// A carb intake's totals are recomputed from the entries linked to it, never from one page of logs:
/// a sync window can end inside a day, so a page may hold only part of a meal.
/// An entry a person linked by hand to another carb intake keeps that link in either form.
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
    ILogger<GoogleHealthNutritionWriter> logger)
{
    public const string Source = DataSources.GoogleHealthConnector;
    private const string Label = "Google Health";
    private const string MealKeyPrefix = "googlehealth-meal:";
    private const int CarbIntakePageSize = 500;

    /// <summary>Stores one page of logs in the form <paramref name="asCarbs"/> names.</summary>
    public async Task WriteAsync(
        IReadOnlyCollection<GoogleHealthNutritionLog> logs, bool asCarbs, WriteOrigin origin, CancellationToken ct)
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

        var stored = (await entries.UpsertAsync(imports, ct)).Entries;
        var owned = await OwnedIntakesAsync(stored, ct);
        var affected = new HashSet<Guid>();
        var withdrawn = new List<Guid>();
        foreach (var meal in stored
                     .Where(entry => entry.Status != ConnectorFoodEntryStatus.Deleted &&
                                     !LinkedByPerson(entry, owned))
                     .GroupBy(entry => MealKey(byKey[entry.ExternalEntryId]), StringComparer.Ordinal))
        {
            var members = meal.ToList();
            CarbIntake intake;
            try
            {
                intake = (await carbIntakes.UpsertAsync(
                    CarbIntakeFor(meal.Key, members, null, byKey[members[0].ExternalEntryId].UtcOffsetMinutes),
                    origin, ct)).Record;
            }
            catch (RecreationBlockedException)
            {
                logger.LogDebug("Skipping a Google Health meal whose carb entry a person deleted");
                continue;
            }

            var moving = members.Where(entry => entry.MatchedCarbIntakeId != intake.Id).ToList();
            foreach (var entry in moving)
                if (entry.MatchedCarbIntakeId is { } previous && owned.Contains(previous))
                    affected.Add(previous);
            withdrawn.AddRange(moving.Where(entry => entry.Status == ConnectorFoodEntryStatus.Pending).Select(entry => entry.Id));
            await entries.SetResolutionAsync(
                moving.Select(entry => entry.Id).ToList(), ConnectorFoodEntryStatus.Matched, intake.Id, ct);
            affected.Add(intake.Id);
        }

        foreach (var id in affected)
            await RecomputeAsync(id, origin, ct);
        await WithdrawSuggestionsAsync(withdrawn, ct);
    }

    /// <summary>
    /// Withdraws the entries consumed in <c>[from, to)</c> that Google no longer has. A pending or
    /// dismissed entry, or a food line of a carb intake this writer owns, is withdrawn and its carb
    /// intake recomputed; one a person linked to another carb intake stays.
    /// </summary>
    public async Task ReconcileAsync(
        DateTimeOffset from, DateTimeOffset to, IReadOnlySet<string> present, CancellationToken ct)
    {
        var missing = (await entries.GetBySourceConsumedInAsync(Source, from, to, ct))
            .Where(entry => !present.Contains(entry.ExternalEntryId))
            .ToList();
        if (missing.Count == 0) return;

        using var system = SystemAuditScope.Push(auditContext);
        var owned = await OwnedIntakesAsync(missing, ct);
        var removed = missing.Where(entry => !LinkedByPerson(entry, owned)).ToList();
        await entries.SetResolutionAsync(
            removed.Select(entry => entry.Id).ToList(), ConnectorFoodEntryStatus.Deleted, null, ct);
        foreach (var id in removed.Select(entry => entry.MatchedCarbIntakeId).OfType<Guid>().Where(owned.Contains).Distinct())
            await RecomputeAsync(id, WriteOrigin.Live, ct);
        await WithdrawSuggestionsAsync(
            removed.Where(entry => entry.Status == ConnectorFoodEntryStatus.Pending).Select(entry => entry.Id).ToList(), ct);
        logger.LogInformation("Withdrew {Count} Google Health food entries Google no longer has", removed.Count);
    }

    /// <summary>
    /// Puts every stored entry into the form <paramref name="asCarbs"/> names. Leaving carbs deletes the
    /// carb intakes this writer owns and returns their entries to pending, so nothing is counted twice.
    /// Entering carbs is done by the next sync of the history, which links each entry it reads.
    /// </summary>
    public async Task SwitchAsync(bool asCarbs, CancellationToken ct)
    {
        if (asCarbs) return;
        using var system = SystemAuditScope.Push(auditContext);
        await RemoveCarbIntakesAsync(releaseEntries: true, ct);
    }

    /// <summary>
    /// Erases every entry and every carb intake this writer stored, for a disconnect.
    /// </summary>
    public async Task PurgeAsync(CancellationToken ct)
    {
        using var system = SystemAuditScope.Push(auditContext);
        await RemoveCarbIntakesAsync(releaseEntries: false, ct);
        await entries.PurgeSourceAsync(Source, keepOut: false, ct);
    }

    /// <summary>
    /// Erases every entry, for a person's delete of the connector's data. Keeping them out leaves a
    /// block per entry; the carb intakes go with the source purge of the record tables.
    /// </summary>
    public Task<int> DeleteAsync(bool allowReimport, CancellationToken ct) =>
        entries.PurgeSourceAsync(Source, keepOut: !allowReimport, ct);

    public Task<ConnectorFoodEntryStats?> DescribeAsync(DateTime? since, DateTime last24Hours, CancellationToken ct) =>
        entries.DescribeSourceAsync(Source, since, last24Hours, ct);

    private async Task RemoveCarbIntakesAsync(bool releaseEntries, CancellationToken ct)
    {
        while (true)
        {
            var page = (await carbIntakes.GetAsync(null, null, null, Source, CarbIntakePageSize, 0, ct: ct))
                .Where(intake => intake.SyncIdentifier?.StartsWith(MealKeyPrefix, StringComparison.Ordinal) == true)
                .ToList();
            if (page.Count == 0) return;
            foreach (var intake in page)
            {
                if (releaseEntries)
                {
                    var members = await entries.GetMatchedToAsync([intake.Id], ct);
                    await entries.SetResolutionAsync(
                        members.Select(entry => entry.Id).ToList(), ConnectorFoodEntryStatus.Pending, null, ct);
                }
                await ReplaceLinesAsync(intake.Id, [], ct);
                await carbIntakes.DeleteAsync(intake.Id, WriteOrigin.Live, ct);
            }
        }
    }

    /// <summary>Sets a carb intake's totals and food lines from the entries linked to it, deleting it when none are.</summary>
    private async Task RecomputeAsync(Guid carbIntakeId, WriteOrigin origin, CancellationToken ct)
    {
        var intake = await carbIntakes.GetByIdAsync(carbIntakeId, ct);
        if (intake is null) return;
        var members = (await entries.GetMatchedToAsync([carbIntakeId], ct))
            .Where(entry => entry.ConnectorSource == Source)
            .ToList();
        if (members.Count == 0)
        {
            await ReplaceLinesAsync(carbIntakeId, [], ct);
            await carbIntakes.DeleteAsync(carbIntakeId, origin, ct);
            return;
        }

        var updated = CarbIntakeFor(intake.SyncIdentifier!, members, intake, intake.UtcOffset);
        await carbIntakes.UpdateAsync(carbIntakeId, updated, origin, ct);
        var start = members.Min(entry => entry.ConsumedAt);
        await ReplaceLinesAsync(carbIntakeId, members.Select(entry => new TreatmentFood
        {
            Id = Guid.CreateVersion7(),
            CarbIntakeId = carbIntakeId,
            FoodId = entry.FoodId,
            Portions = entry.Servings,
            Carbs = entry.Carbs,
            TimeOffsetMinutes = (int)(entry.ConsumedAt - start).TotalMinutes,
            FoodName = entry.Food?.Name is { Length: > 0 } name ? name : entry.MealName,
            CarbsPerPortion = entry.Servings > 0 ? entry.Carbs / entry.Servings : null,
            FatPerPortion = entry.Servings > 0 ? entry.Fat / entry.Servings : null,
            ProteinPerPortion = entry.Servings > 0 ? entry.Protein / entry.Servings : null,
        }).ToList(), ct);
    }

    private async Task ReplaceLinesAsync(Guid carbIntakeId, IReadOnlyCollection<TreatmentFood> lines, CancellationToken ct)
    {
        foreach (var line in await treatmentFoods.GetByCarbIntakeIdAsync(carbIntakeId, ct))
            await treatmentFoods.DeleteAsync(line.Id, ct);
        if (lines.Count > 0)
            await treatmentFoods.CreateManyAsync(lines, ct);
    }

    private static CarbIntake CarbIntakeFor(
        string syncIdentifier, IReadOnlyCollection<ConnectorFoodEntry> members, CarbIntake? stored, int? utcOffset)
    {
        var intake = stored ?? new CarbIntake();
        intake.Timestamp = members.Min(entry => entry.ConsumedAt).UtcDateTime;
        intake.UtcOffset = utcOffset;
        intake.Carbs = (double)members.Sum(entry => entry.Carbs);
        intake.FatGrams = (double)members.Sum(entry => entry.Fat);
        intake.ProteinGrams = (double)members.Sum(entry => entry.Protein);
        intake.Device = Label;
        intake.App = Label;
        intake.DataSource = Source;
        intake.SyncIdentifier = syncIdentifier;
        return intake;
    }

    /// <summary>The carb intakes among the entries' links that this writer owns.</summary>
    private async Task<HashSet<Guid>> OwnedIntakesAsync(IEnumerable<ConnectorFoodEntry> stored, CancellationToken ct)
    {
        var linked = stored
            .Where(entry => entry.Status == ConnectorFoodEntryStatus.Matched)
            .Select(entry => entry.MatchedCarbIntakeId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        if (linked.Count == 0) return [];
        return (await carbIntakes.GetByIdsAsync(linked, ct))
            .Where(intake => intake.DataSource == Source &&
                             intake.SyncIdentifier?.StartsWith(MealKeyPrefix, StringComparison.Ordinal) == true)
            .Select(intake => intake.Id)
            .ToHashSet();
    }

    /// <summary>Whether a person linked the entry to a carb intake this writer does not own.</summary>
    private static bool LinkedByPerson(ConnectorFoodEntry entry, HashSet<Guid> owned) =>
        entry.Status == ConnectorFoodEntryStatus.Matched &&
        !(entry.MatchedCarbIntakeId is { } linked && owned.Contains(linked));

    private async Task WithdrawSuggestionsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0 || await SubjectAsync(ct) is not { } subject) return;
        foreach (var id in entryIds)
            await mealMatching.WithdrawSuggestionAsync(subject, id, ct);
    }

    private Task<string?> SubjectAsync(CancellationToken ct) =>
        owners.GetOwnerSubjectIdAsync(tenant.TenantId, ct);

    /// <summary>
    /// The meal a log belongs to: its meal type on the local day it was eaten. Without an offset the day
    /// is the UTC day.
    /// </summary>
    internal static string MealKey(GoogleHealthNutritionLog log)
    {
        var eaten = DateTimeOffset.FromUnixTimeMilliseconds(log.StartMills)
            .ToOffset(TimeSpan.FromMinutes(log.UtcOffsetMinutes ?? 0));
        return $"{MealKeyPrefix}{eaten:yyyy-MM-dd}:{log.MealType ?? "UNSPECIFIED"}";
    }

    internal static ConnectorFoodEntryImport ToImport(string key, GoogleHealthNutritionLog log)
    {
        var consumed = DateTimeOffset.FromUnixTimeMilliseconds(log.StartMills)
            .ToOffset(TimeSpan.FromMinutes(log.UtcOffsetMinutes ?? 0));
        var servings = log.ServingAmount is > 0 ? log.ServingAmount.Value : 1m;
        var carbs = log.CarbsGrams ?? 0;
        var protein = log.ProteinGrams ?? 0;
        var fat = log.FatGrams ?? 0;
        var energy = (log.EnergyKcal ?? 0) * NutritionConstants.KilojoulesPerKilocalorieDecimal;
        var foodId = FoodExternalId(log);
        return new ConnectorFoodEntryImport
        {
            ConnectorSource = Source,
            ExternalEntryId = key,
            ExternalFoodId = foodId ?? string.Empty,
            ConsumedAt = consumed,
            MealName = MealName(log.MealType),
            Carbs = carbs,
            Protein = protein,
            Fat = fat,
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
                    Name = Truncate(log.FoodName, ColumnLengths.Food.Name),
                    Carbs = carbs / servings,
                    Protein = protein / servings,
                    Fat = fat / servings,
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
        return description is null ? null : Truncate(description, ColumnLengths.ConnectorFoodEntry.ServingDescription);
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
        _ => Truncate(mealType, ColumnLengths.ConnectorFoodEntry.MealName),
    };

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
