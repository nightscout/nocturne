using Nocturne.API.Services.Audit;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Takes a served food-log carb intake (<see cref="FoodLogCarbs.Live"/>) out of what loops read once it no
/// longer holds what the connector first sent: the served row is deleted, which a loop that read it takes
/// as a removal, and a held copy (<see cref="FoodLogCarbs.Held"/>) carries on with its food lines and the
/// food entries matched to it. A connector's re-read and a person's edit both go through it.
/// </summary>
public sealed class FoodLogCarbHolds(
    ICarbIntakeRepository carbIntakes,
    ITreatmentFoodRepository treatmentFoods,
    IConnectorFoodEntryRepository entries,
    IAuditContext auditContext)
{
    /// <summary>Whether <paramref name="intake"/> is a food log's intake that loops read.</summary>
    public static bool IsServed(CarbIntake intake) =>
        intake.SyncIdentifier is { } key &&
        key.StartsWith(FoodLogCarbs.SyncIdentifierPrefix, StringComparison.Ordinal) &&
        key.EndsWith(FoodLogCarbs.LiveSuffix, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="edited"/> changes anything of <paramref name="stored"/> a person enters: any such
    /// change takes a served entry out of what loops read. The device, app and data source name the writer, so
    /// a client that sends its own does not edit the entry.
    /// </summary>
    public static bool EditsTheEntry(CarbIntake stored, CarbIntake edited) =>
        stored.Timestamp != edited.Timestamp ||
        stored.UtcOffset != edited.UtcOffset ||
        stored.Carbs != edited.Carbs ||
        stored.CarbTime != edited.CarbTime ||
        stored.AbsorptionTime != edited.AbsorptionTime ||
        stored.FatGrams != edited.FatGrams ||
        stored.ProteinGrams != edited.ProteinGrams;

    /// <summary>The fields of <paramref name="intake"/> a held copy carries on; its id and key are set by <see cref="HoldAsync"/>.</summary>
    public static CarbIntake CopyOf(CarbIntake intake) => new()
    {
        Timestamp = intake.Timestamp,
        UtcOffset = intake.UtcOffset,
        Device = intake.Device,
        App = intake.App,
        CorrelationId = intake.CorrelationId,
        AdditionalProperties = intake.AdditionalProperties,
        Carbs = intake.Carbs,
        CarbTime = intake.CarbTime,
        AbsorptionTime = intake.AbsorptionTime,
        FatGrams = intake.FatGrams,
        ProteinGrams = intake.ProteinGrams,
        FoodType = intake.FoodType,
    };

    /// <summary>
    /// Deletes <paramref name="served"/> and stores <paramref name="held"/>, which holds its new content, in
    /// its place under the held key, with the served row's food lines and matched food entries. The delete is
    /// the system's, so it never blocks the entry's intake being written again. Null when a person deleted
    /// the held key before.
    /// </summary>
    public async Task<CarbIntake?> HoldAsync(CarbIntake served, CarbIntake held, WriteOrigin origin, CancellationToken ct)
    {
        held = PersonEdits.Onto(served, held, auditContext);
        held.Id = Guid.CreateVersion7();
        held.DataSource = served.DataSource;
        held.SyncIdentifier = served.SyncIdentifier![..^FoodLogCarbs.LiveSuffix.Length] + FoodLogCarbs.HeldSuffix;
        held.LegacyId = null;

        var lines = await treatmentFoods.GetByCarbIntakeIdAsync(served.Id, ct);
        var matched = (await entries.GetMatchedToAsync([served.Id], ct)).Select(entry => entry.Id).ToList();
        using (SystemAuditScope.Push(auditContext))
            await carbIntakes.DeleteWrittenAsync(served.DataSource!, [served.Id], origin, ct);

        CarbIntake stored;
        try
        {
            stored = (await carbIntakes.UpsertAsync(held, origin, ct)).Record;
        }
        catch (RecreationBlockedException)
        {
            return null;
        }

        foreach (var line in lines)
            await treatmentFoods.DeleteAsync(line.Id, ct);
        foreach (var line in lines)
            line.CarbIntakeId = stored.Id;
        if (lines.Count > 0)
            await treatmentFoods.CreateManyAsync(lines, ct);
        if (matched.Count > 0)
            await entries.SetResolutionAsync(matched, ConnectorFoodEntryStatus.Matched, stored.Id, ct);
        return stored;
    }
}
