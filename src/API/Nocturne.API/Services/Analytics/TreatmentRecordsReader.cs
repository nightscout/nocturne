using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// What <see cref="TreatmentRecordsReader.ReadAsync"/> read: a list per kind, newest first, empty for a kind it did
/// not read. <paramref name="Read"/> has the kinds it read: those asked for that the caller's scopes allow.
/// <paramref name="Limited"/> has the kinds whose read stopped at <see cref="TreatmentRecordsReader.RecordLimit"/>, so
/// their lists hold only the latest records.
/// </summary>
public sealed record TreatmentRecords(
    IReadOnlySet<TreatmentRecordKind> Read,
    IReadOnlySet<TreatmentRecordKind> Limited,
    IReadOnlyList<Bolus> Boluses,
    IReadOnlyList<CarbIntake> CarbIntakes,
    IReadOnlyList<BGCheck> BgChecks,
    IReadOnlyList<Note> Notes,
    IReadOnlyList<DeviceEvent> DeviceEvents,
    IReadOnlyList<BasalInjection> BasalInjections,
    IReadOnlyList<TempBasal> TempBasals,
    IReadOnlyList<StateSpan> Overrides,
    IReadOnlyList<StateSpan> TemporaryTargets);

/// <summary>
/// The one read of treatment records in a range, which the Treatment Log's figures
/// (<c>TreatmentLogController</c>) and the <c>treatments</c> report dataset share. Each caller names the kinds it
/// reads; a kind is read only when the caller holds the scope its list route requires (<see cref="ScopeOf"/>),
/// as share RLS does not cover signed-in members. A repository is resolved only for a kind that is read.
/// </summary>
public sealed class TreatmentRecordsReader(IServiceProvider services)
{
    /// <summary>
    /// Records read per kind, the latest first. Matches what the Treatment Log's table asks each list route for, so
    /// its figures cover the same records the table shows.
    /// </summary>
    public const int RecordLimit = 10_000;

    /// <summary>The scope a kind's list route requires.</summary>
    public static string ScopeOf(TreatmentRecordKind kind) => kind switch
    {
        TreatmentRecordKind.BgCheck => Scope.GlucoseRead,
        TreatmentRecordKind.DeviceEvent => Scope.DevicesRead,
        _ => Scope.TreatmentsRead,
    };

    /// <summary>The scope a kind's own route requires to delete or restore a record.</summary>
    public static string WriteScopeOf(TreatmentRecordKind kind) => kind switch
    {
        TreatmentRecordKind.BgCheck => Scope.GlucoseReadWrite,
        TreatmentRecordKind.DeviceEvent => Scope.DevicesReadWrite,
        _ => Scope.TreatmentsReadWrite,
    };

    /// <summary>The records of each kind of <paramref name="kinds"/> that <paramref name="granted"/> allows, from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public async Task<TreatmentRecords> ReadAsync(
        IEnumerable<TreatmentRecordKind> kinds, IReadOnlySet<string> granted, DateTime from, DateTime to, CancellationToken ct)
    {
        var read = kinds.Where(k => Scope.Satisfies(granted, ScopeOf(k))).ToHashSet();

        var boluses = Of(read, TreatmentRecordKind.Bolus, () => Get<IBolusRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var carbs = Of(read, TreatmentRecordKind.Carbs, () => Get<ICarbIntakeRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var bgChecks = Of(read, TreatmentRecordKind.BgCheck, () => Get<IBGCheckRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var notes = Of(read, TreatmentRecordKind.Note, () => Get<INoteRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var deviceEvents = Of(read, TreatmentRecordKind.DeviceEvent, () => Get<IDeviceEventRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var injections = Of(read, TreatmentRecordKind.BasalInjection,
            () => Get<IBasalInjectionRepository>().GetAsync(from, to, null, null, RecordLimit, 0, descending: true, ct));
        var temps = Of(read, TreatmentRecordKind.TempBasal, () => Get<ITempBasalRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct));
        var overrides = Of(read, TreatmentRecordKind.Override, () => Get<IStateSpanService>().GetStateSpansInCategoriesAsync(
            [StateSpanCategory.Override], null, from, to, null, null, RecordLimit, 0, true, ct));
        var targets = Of(read, TreatmentRecordKind.TemporaryTarget,
            async () => (IEnumerable<StateSpan>)await Get<IStateSpanService>().GetTemporaryTargetRunsAsync(from, to, RecordLimit, ct));

        await Task.WhenAll(boluses, carbs, bgChecks, notes, deviceEvents, injections, temps, overrides, targets);

        var counts = new Dictionary<TreatmentRecordKind, int>
        {
            [TreatmentRecordKind.Bolus] = boluses.Result.Count,
            [TreatmentRecordKind.Carbs] = carbs.Result.Count,
            [TreatmentRecordKind.BgCheck] = bgChecks.Result.Count,
            [TreatmentRecordKind.Note] = notes.Result.Count,
            [TreatmentRecordKind.DeviceEvent] = deviceEvents.Result.Count,
            [TreatmentRecordKind.BasalInjection] = injections.Result.Count,
            [TreatmentRecordKind.TempBasal] = temps.Result.Count,
            [TreatmentRecordKind.Override] = overrides.Result.Count,
            [TreatmentRecordKind.TemporaryTarget] = targets.Result.Count,
        };
        return new TreatmentRecords(
            read,
            counts.Where(c => c.Value >= RecordLimit).Select(c => c.Key).ToHashSet(),
            boluses.Result, carbs.Result, bgChecks.Result, notes.Result, deviceEvents.Result, injections.Result,
            temps.Result, overrides.Result, targets.Result);
    }

    private T Get<T>() where T : notnull => services.GetRequiredService<T>();

    private static async Task<IReadOnlyList<T>> Of<T>(
        IReadOnlySet<TreatmentRecordKind> read, TreatmentRecordKind kind, Func<Task<IEnumerable<T>>> get) =>
        read.Contains(kind) ? [.. await get()] : [];
}
