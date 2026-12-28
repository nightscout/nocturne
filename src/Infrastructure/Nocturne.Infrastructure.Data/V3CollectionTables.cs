using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// The tables each Nightscout v3 collection's documents are stored in. A v3 history read sends a
/// deleted document whole, with <c>isValid: false</c>, and AndroidAPS maps it back by its date,
/// event type and type-specific fields, so a soft-deleted row of these tables is kept for as long as
/// Nightscout keeps the document: until the user erases it.
/// </summary>
public static class V3CollectionTables
{
    public static readonly IReadOnlyDictionary<V3Collection, V3CollectionStorage> Collections =
        new Dictionary<V3Collection, V3CollectionStorage>
        {
            [V3Collection.Entries] = new(
                [typeof(SensorGlucoseEntity), typeof(MeterGlucoseEntity), typeof(CalibrationEntity)],
                ErasureLeavesBlock: true),
            [V3Collection.Treatments] = new(
                [
                    typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(BGCheckEntity), typeof(NoteEntity),
                    typeof(DeviceEventEntity), typeof(TempBasalEntity), typeof(BolusCalculationEntity),
                    typeof(ProfileActivationEntity), typeof(StateSpanEntity),
                ],
                ErasureLeavesBlock: true),
            [V3Collection.DeviceStatus] = new(
                [
                    typeof(ApsSnapshotEntity), typeof(PumpSnapshotEntity), typeof(UploaderSnapshotEntity),
                    typeof(DeviceStatusExtrasEntity),
                ],
                ErasureLeavesBlock: true)
            {
                PurgeableParts = [typeof(SensorStateReportEntity)],
            },
            [V3Collection.Food] = new([typeof(FoodEntity)], ErasureLeavesBlock: true),
            [V3Collection.Profile] = new(
                [
                    typeof(TherapySettingsEntity), typeof(BasalScheduleEntity), typeof(CarbRatioScheduleEntity),
                    typeof(SensitivityScheduleEntity), typeof(TargetRangeScheduleEntity),
                ],
                ErasureLeavesBlock: true),
            // AAPS erases a client-control pairing secret and then writes the same identifier again.
            [V3Collection.Settings] = new([typeof(SettingsEntity)], ErasureLeavesBlock: false),
        };

    /// <summary>
    /// The table of every entity in <see cref="V3CollectionStorage.Entities"/>, the tables no purge reaches.
    /// </summary>
    public static IReadOnlySet<string> TableNames(IModel model) =>
        Collections.Values.SelectMany(collection => collection.Entities)
            .Select(type => model.FindEntityType(type)!.GetTableName()!)
            .ToHashSet(StringComparer.Ordinal);
}

/// <summary>Where one v3 collection's documents are stored, and what erasing one leaves.</summary>
/// <param name="Entities">The entities a document is decomposed into.</param>
/// <param name="ErasureLeavesBlock">
/// Whether an erased document leaves a data-free re-creation block, so neither a re-upload nor a
/// connector resync stores it again. A collection whose clients erase a document and then write the
/// same identifier again on purpose leaves none.
/// </param>
public sealed record V3CollectionStorage(IReadOnlyList<Type> Entities, bool ErasureLeavesBlock)
{
    /// <summary>
    /// The entities whose rows share a document's correlation id and are deleted and erased with it,
    /// but which no v3 read serves, so the retention purge still takes the rows a user deleted.
    /// </summary>
    public IReadOnlyList<Type> PurgeableParts { get; init; } = [];
}
