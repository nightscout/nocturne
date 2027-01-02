using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A row whose amount its source changed keeps its first legacy id and holds the sync key the source now makes. A time
/// zone correction names it by that key, also for a dose that is no longer published.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ChangedDoseRedateTests : IDisposable
{
    private const string Source = "glooko-connector";
    private static readonly DateTime Noon = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static Bolus Dose(string? legacyId, string? syncKey, double units, DateTime at) =>
        new() { Timestamp = at, Insulin = units, DataSource = Source, LegacyId = legacyId, SyncIdentifier = syncKey };

    private Task<List<(double Insulin, DateTime At)>> RowsAsync() =>
        _store.Context.Boluses.AsNoTracking().OrderBy(row => row.Insulin).Select(row => new ValueTuple<double, DateTime>(row.Insulin, row.Timestamp)).ToListAsync();

    [Fact]
    public async Task A_changed_bolus_moves_with_the_record_that_has_its_sync_key()
    {
        await _store.Publisher.PublishBolusesAsync([Dose("six", "six", 6, Noon), Dose("other", "other", 9, Noon)], Source, WriteOrigin.Backfill);
        (await _store.Publisher.ReplaceChangedBolusesAsync(
            [new ChangedRecord<Bolus>(["six"], 6, Dose("four", "four", 4, Noon))], Source, WriteOrigin.Backfill)).Should().Be(1);

        (await _store.Publisher.RedateBolusesAsync([Dose("four", null, 0, Noon.AddHours(-1))], Source)).Should().BeTrue();

        (await RowsAsync()).Should().Equal((4, Noon.AddHours(-1)), (9, Noon));
    }

    [Fact]
    public async Task A_bolus_stored_with_no_legacy_id_moves()
    {
        await _store.Publisher.PublishBolusesAsync([Dose(null, "six", 6, Noon)], Source, WriteOrigin.Backfill);

        (await _store.Publisher.RedateBolusesAsync([Dose("six", "six", 6, Noon.AddHours(-1))], Source)).Should().BeTrue();

        (await RowsAsync()).Should().Equal((6, Noon.AddHours(-1)));
    }

    /// <summary>A dose stored before its source gave it a sync key is found by its legacy id, also once it was sent again with one.</summary>
    [Fact]
    public async Task A_basal_injection_stored_with_no_sync_key_takes_the_change_and_moves_in_its_one_row()
    {
        static BasalInjection Basal(string key, string? syncKey, double units, DateTime at) =>
            new() { Timestamp = at, Units = units, DataSource = Source, LegacyId = key, SyncIdentifier = syncKey };
        await _store.Publisher.PublishBasalInjectionsAsync([Basal("ten", null, 10, Noon)], Source, WriteOrigin.Backfill);
        await _store.Publisher.PublishBasalInjectionsAsync([Basal("ten", "pen_ten", 10, Noon)], Source, WriteOrigin.Backfill);
        var stored = (await _store.Publisher.GetStoredBasalInjectionsAsync(Source, Noon, Noon)).Single();
        stored.SyncIdentifier.Should().BeNull();
        (await _store.Publisher.GetStoredBasalInjectionsAsync(Source, ["ten"])).Values.Single().Id.Should().Be(stored.Id);

        (await _store.Publisher.ReplaceChangedBasalInjectionsAsync(
            [new ChangedRecord<BasalInjection>(["ten"], 10, Basal("eight", "pen_eight", 8, Noon))],
            Source, WriteOrigin.Backfill)).Should().Be(1);
        await _store.Publisher.PublishBasalInjectionsAsync([Basal("eight", "pen_eight", 8, Noon)], Source, WriteOrigin.Backfill);
        (await _store.Publisher.RedateBasalInjectionsAsync([Basal("eight", "pen_eight", 8, Noon.AddHours(-1))], Source)).Should().BeTrue();

        var row = await _store.Context.BasalInjections.AsNoTracking().SingleAsync();
        (row.Id, row.Units, row.Timestamp, row.LegacyId, row.SyncIdentifier)
            .Should().Be((stored.Id, 8d, Noon.AddHours(-1), "ten", "pen_eight"));
    }

    /// <summary>The curve of a dose is that of the time of the dose, and each sync sends the doses of its window again.</summary>
    [Fact]
    public async Task A_pen_dose_sent_again_or_corrected_keeps_the_curve_it_was_stored_with()
    {
        var mapper = new GlookoV4TreatmentMapper(Source, OneZoneGlookoTime.Unzoned(), NullLogger.Instance);
        async Task PublishAsync(double units, double? was = null)
        {
            GlookoV3InsulinDataPoint[] Pen(string name) => [new() { X = new DateTimeOffset(Noon).ToUnixTimeSeconds(), Value = units, Name = name }];
            var (basals, boluses) = mapper.MapV3ManualInsulin(
                new GlookoV3GraphResponse { Series = new GlookoV3Series { GkInsulinBolus = Pen("Humalog"), GkInsulinBasal = Pen("Tresiba") } });
            (basals[0].DataSource, boluses[0].DataSource) = (Source, Source);
            if (was is { } stored)
            {
                (await _store.Publisher.ReplaceChangedBolusesAsync(
                    [new ChangedRecord<Bolus>([_store.Context.Boluses.AsNoTracking().Single().SyncIdentifier!], stored, boluses[0])], Source, WriteOrigin.Backfill)).Should().Be(1);
                (await _store.Publisher.ReplaceChangedBasalInjectionsAsync(
                    [new ChangedRecord<BasalInjection>([_store.Context.BasalInjections.AsNoTracking().Single().SyncIdentifier!], stored, basals[0])], Source, WriteOrigin.Backfill)).Should().Be(1);
            }

            await _store.Publisher.PublishBolusesAsync(boluses, Source, WriteOrigin.Backfill);
            await _store.Publisher.PublishBasalInjectionsAsync(basals, Source, WriteOrigin.Backfill);
        }
        async Task SetCurveAsync(double dia)
        {
            foreach (var insulin in await _store.Insulins.GetAllAsync())
            {
                insulin.Dia = dia;
                await _store.Insulins.UpdateAsync(insulin.Id, insulin, WriteOrigin.Live);
            }
        }
        async Task<double[]> CurvesAsync() =>
        [
            (await _store.Publisher.GetStoredBolusesAsync(Source, Noon, Noon)).Single().InsulinContext!.Dia,
            (await _store.Publisher.GetStoredBasalInjectionsAsync(Source, Noon, Noon)).Single().InsulinContext!.Dia,
        ];
        await PublishAsync(10);
        var curves = await CurvesAsync();

        await SetCurveAsync(7.25);
        await PublishAsync(10);
        (await CurvesAsync()).Should().Equal(curves);

        await PublishAsync(8, was: 10);
        (await CurvesAsync()).Should().Equal(curves);
        (await _store.Context.Boluses.AsNoTracking().SingleAsync()).Insulin.Should().Be(8);
        (await _store.Context.BasalInjections.AsNoTracking().SingleAsync()).Units.Should().Be(8);
    }

    /// <summary>The amount a person set is not the one the change was read for.</summary>
    [Fact]
    public async Task A_basal_injection_that_holds_another_amount_by_now_keeps_it()
    {
        var basal = new BasalInjection { Timestamp = Noon, Units = 11, DataSource = Source, LegacyId = "ten", SyncIdentifier = "ten" };
        await _store.Publisher.PublishBasalInjectionsAsync([basal], Source, WriteOrigin.Backfill);

        (await _store.Publisher.ReplaceChangedBasalInjectionsAsync(
            [new ChangedRecord<BasalInjection>(["ten"], 10, new BasalInjection { Timestamp = Noon, Units = 8, DataSource = Source, LegacyId = "eight", SyncIdentifier = "eight" })],
            Source, WriteOrigin.Backfill)).Should().Be(0);

        (await _store.Context.BasalInjections.AsNoTracking().SingleAsync()).Units.Should().Be(11);
    }

    [Fact]
    public async Task The_carbs_of_a_changed_bolus_move_too()
    {
        static CarbIntake Carbs(string key, DateTime at) =>
            new() { Timestamp = at, Carbs = 40, DataSource = Source, LegacyId = key, SyncIdentifier = key };
        await _store.Publisher.PublishCarbIntakesAsync([Carbs("six", Noon)], Source, WriteOrigin.Backfill);
        await _store.Publisher.ReplaceChangedCarbIntakesAsync(
            [new ChangedRecord<CarbIntake>(["six"], 40, Carbs("four", Noon))], Source, WriteOrigin.Backfill);

        (await _store.Publisher.RedateCarbIntakesAsync([Carbs("four", Noon.AddHours(-1))], Source)).Should().BeTrue();

        (await _store.Context.CarbIntakes.AsNoTracking().SingleAsync()).Timestamp.Should().Be(Noon.AddHours(-1));
    }
}
