using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Takes a served food-log carb intake (<see cref="FoodLogCarbs.Live"/>) out of what loops read once it no
/// longer holds what the connector first sent: the served row is deleted, which a loop that read it takes
/// as a removal, and a held copy (<see cref="FoodLogCarbs.Held"/>) carries on with its food lines and the
/// food entries matched to it. A connector's re-read and a person's edit both go through it.
/// </summary>
public sealed class FoodLogCarbHolds(ICarbIntakeRepository carbIntakes, IAuditContext auditContext)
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
    /// Stores <paramref name="held"/>, which holds the new content of <paramref name="served"/>, in its place under
    /// the held key (<see cref="ICarbIntakeRepository.HoldFoodLogAsync"/>). The delete is the system's, so it never
    /// blocks the entry's intake being written again. Null with nothing written when <paramref name="served"/> is not
    /// live any more.
    /// </summary>
    public Task<CarbIntake?> HoldAsync(CarbIntake served, CarbIntake held, WriteOrigin origin, CancellationToken ct)
    {
        held = PersonEdits.Onto(served, held, auditContext);
        held.Id = Guid.CreateVersion7();
        held.DataSource = served.DataSource;
        held.SyncIdentifier = served.SyncIdentifier![..^FoodLogCarbs.LiveSuffix.Length] + FoodLogCarbs.HeldSuffix;
        held.LegacyId = null;
        return carbIntakes.HoldFoodLogAsync(served.Id, held, origin, ct);
    }
}
