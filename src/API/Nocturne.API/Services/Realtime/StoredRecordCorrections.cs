using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends the native V4 events of a write so that a client ends with what reads show, whatever other write changed
/// the same records meanwhile (<see cref="OverlappingWrites"/>).
/// </summary>
/// <param name="treatments">The notes that the treatment events of a write look for too.</param>
/// <param name="readings">The notes of glucose and device snapshots: a large upload of them would push those of treatments out.</param>
/// <param name="contexts">Opens a context as the writer.</param>
internal sealed class StoredRecordCorrections(
    OverlappingWrites treatments,
    [FromKeyedServices(typeof(StoredRecordCorrections))] OverlappingWrites readings,
    INocturneDbContextFactory contexts)
{
    private delegate Task<IReadOnlyList<StoredRecord>> Read(NocturneDbContext db, IReadOnlyCollection<Guid> rows);

    /// <summary>A record as stored, and whether reads show it.</summary>
    private readonly record struct StoredRecord(object Record, bool Shown);

    private static readonly IReadOnlyDictionary<Type, Read> Reads = new Dictionary<Type, Read>
    {
        [typeof(Bolus)] = ReadOf<BolusEntity>(BolusMapper.ToDomainModel),
        [typeof(CarbIntake)] = ReadOf<CarbIntakeEntity>(CarbIntakeMapper.ToDomainModel),
        [typeof(BGCheck)] = ReadOf<BGCheckEntity>(BGCheckMapper.ToDomainModel),
        [typeof(BolusCalculation)] = ReadOf<BolusCalculationEntity>(BolusCalculationMapper.ToDomainModel),
        [typeof(DeviceEvent)] = ReadOf<DeviceEventEntity>(DeviceEventMapper.ToDomainModel),
        [typeof(Note)] = ReadOf<NoteEntity>(NoteMapper.ToDomainModel),
        [typeof(TempBasal)] = ReadOf<TempBasalEntity>(TempBasalMapper.ToDomainModel),
        [typeof(StateSpan)] = ReadOf<StateSpanEntity>(StateSpanMapper.ToDomainModel),
        [typeof(SensorGlucose)] = ReadOf<SensorGlucoseEntity>(SensorGlucoseMapper.ToDomainModel),
        [typeof(MeterGlucose)] = ReadOf<MeterGlucoseEntity>(MeterGlucoseMapper.ToDomainModel),
        [typeof(Calibration)] = ReadOf<CalibrationEntity>(CalibrationMapper.ToDomainModel),
        [typeof(BasalInjection)] = ReadOf<BasalInjectionEntity>(BasalInjectionMapper.ToDomainModel),
        [typeof(ApsSnapshot)] = ReadOf<ApsSnapshotEntity>(ApsSnapshotMapper.ToDomainModel),
        [typeof(PumpSnapshot)] = ReadOf<PumpSnapshotEntity>(PumpSnapshotMapper.ToDomainModel),
        [typeof(UploaderSnapshot)] = ReadOf<UploaderSnapshotEntity>(UploaderSnapshotMapper.ToDomainModel),
    };

    private static readonly IReadOnlySet<Type> Readings = new HashSet<Type>
    {
        typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration),
        typeof(ApsSnapshot), typeof(PumpSnapshot), typeof(UploaderSnapshot),
    };

    /// <summary>
    /// Runs <paramref name="send"/>, the events of a write that changed <paramref name="rows"/> of
    /// <paramref name="model"/>, then <paramref name="correct"/> with each record another write changed too, as it is
    /// stored now, and whether reads show it.
    /// </summary>
    /// <remarks>
    /// The records are read as the writer reads them, so one its history clamp hides is not corrected.
    /// </remarks>
    public async Task SendAsync(
        Type model, IReadOnlyCollection<Guid> rows, Func<Task> send, Func<object, bool, Task> correct)
    {
        if (!Reads.TryGetValue(model, out var read))
        {
            await send();
            return;
        }

        var writes = Readings.Contains(model) ? readings : treatments;
        writes.Note(rows);
        await send();
        await writes.CorrectAsync(rows, async moved =>
        {
            foreach (var (record, shown) in await StoredAsync(read, moved))
                await correct(record, shown);
        });
    }

    private async Task<IReadOnlyList<StoredRecord>> StoredAsync(Read read, IReadOnlyCollection<Guid> rows)
    {
        await using var db = await contexts.CreateAsync(CancellationToken.None);
        return await read(db, rows);
    }

    private static Read ReadOf<TEntity>(Func<TEntity, object> toRecord)
        where TEntity : class, IIdentified, ISoftDeletable =>
        async (db, rows) =>
        [
            .. (await db.LookUpPlannedForAsync(
                    rows.Count,
                    ct => db.Set<TEntity>().IncludingDeleted().AsNoTracking().Where(e => rows.Contains(e.Id)).ToListAsync(ct),
                    CancellationToken.None))
                .Select(e => new StoredRecord(toRecord(e), e is { DeletedAt: null } and not IDuplicateFlagged { IsDuplicate: true })),
        ];
}
