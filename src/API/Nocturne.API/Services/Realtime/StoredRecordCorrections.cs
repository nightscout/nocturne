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
/// <remarks>
/// Reads show a sensor reading that is a copy, so it is gone only when it is deleted.
/// </remarks>
internal sealed class StoredRecordCorrections(OverlappingWrites writes, INocturneDbContextFactory contexts)
{
    private delegate Task<IReadOnlyList<StoredRecord>> Read(NocturneDbContext db, IReadOnlyCollection<Guid> rows);

    /// <summary>A record as stored, and whether reads show it.</summary>
    private readonly record struct StoredRecord(object Record, bool Shown);

    private static readonly IReadOnlyDictionary<Type, Read> Reads = new Dictionary<Type, Read>
    {
        [typeof(Bolus)] = ReadWithoutCopiesOf<BolusEntity>(BolusMapper.ToDomainModel),
        [typeof(CarbIntake)] = ReadWithoutCopiesOf<CarbIntakeEntity>(CarbIntakeMapper.ToDomainModel),
        [typeof(BGCheck)] = ReadWithoutCopiesOf<BGCheckEntity>(BGCheckMapper.ToDomainModel),
        [typeof(BolusCalculation)] = ReadWithoutCopiesOf<BolusCalculationEntity>(BolusCalculationMapper.ToDomainModel),
        [typeof(DeviceEvent)] = ReadWithoutCopiesOf<DeviceEventEntity>(DeviceEventMapper.ToDomainModel),
        [typeof(Note)] = ReadWithoutCopiesOf<NoteEntity>(NoteMapper.ToDomainModel),
        [typeof(TempBasal)] = ReadWithoutCopiesOf<TempBasalEntity>(TempBasalMapper.ToDomainModel),
        [typeof(StateSpan)] = ReadWithoutCopiesOf<StateSpanEntity>(StateSpanMapper.ToDomainModel),
        [typeof(SensorGlucose)] = ReadOf<SensorGlucoseEntity>(SensorGlucoseMapper.ToDomainModel),
        [typeof(MeterGlucose)] = ReadOf<MeterGlucoseEntity>(MeterGlucoseMapper.ToDomainModel),
        [typeof(Calibration)] = ReadOf<CalibrationEntity>(CalibrationMapper.ToDomainModel),
        [typeof(BasalInjection)] = ReadOf<BasalInjectionEntity>(BasalInjectionMapper.ToDomainModel),
        [typeof(ApsSnapshot)] = ReadOf<ApsSnapshotEntity>(ApsSnapshotMapper.ToDomainModel),
        [typeof(PumpSnapshot)] = ReadOf<PumpSnapshotEntity>(PumpSnapshotMapper.ToDomainModel),
        [typeof(UploaderSnapshot)] = ReadOf<UploaderSnapshotEntity>(UploaderSnapshotMapper.ToDomainModel),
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

    private static Read ReadWithoutCopiesOf<TEntity>(Func<TEntity, object> toRecord)
        where TEntity : class, IDuplicateFlagged, ISoftDeletable => ReadOf(toRecord, e => !e.IsDuplicate);

    /// <param name="toRecord">Maps a row.</param>
    /// <param name="served">Whether reads show a row that is not deleted; all of them when not given.</param>
    private static Read ReadOf<TEntity>(Func<TEntity, object> toRecord, Func<TEntity, bool>? served = null)
        where TEntity : class, IIdentified, ISoftDeletable =>
        async (db, rows) =>
        [
            .. (await db.LookUpPlannedForAsync(
                    rows.Count,
                    ct => db.Set<TEntity>().IncludingDeleted().AsNoTracking().Where(e => rows.Contains(e.Id)).ToListAsync(ct),
                    CancellationToken.None))
                .Select(e => new StoredRecord(toRecord(e), e.DeletedAt is null && served?.Invoke(e) != false)),
        ];
}
