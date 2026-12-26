using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A record a connector builds that PostgreSQL cannot store is refused alone, counted in the sync and kept in the
/// rejected uploads, and the records beside it are stored.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ConnectorUnstorableRecordIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "glooko-connector";

    private static readonly DateTime Start =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds()).UtcDateTime;

    private static readonly string TooLong = new('x', 300);

    private static DateTime At(int minutes) => Start.AddMinutes(minutes);

    /// <summary>Publishes a record that fits, one that does not, and one that fits.</summary>
    private sealed record Case(
        string RecordType, Func<IConnectorPublisher, string[], Task<bool>> Publish, Func<NocturneDbContext, Task<int>> Stored);

    private static T[] Of<T>(string[] ids, Func<string, DateTime, T> record) => [.. ids.Select((id, i) => record(id, At(i * 10)))];

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["bolus by legacy id"] = new("bolus",
            (p, ids) => p.Treatments.PublishBolusesAsync(
                Of(ids, (id, at) => new Bolus { LegacyId = id, Timestamp = at, Insulin = 1, DataSource = Source }), Source, WriteOrigin.Live),
            db => db.Set<BolusEntity>().CountAsync()),
        ["bolus by sync identifier"] = new("bolus",
            (p, ids) => p.Treatments.PublishBolusesAsync(
                Of(ids, (id, at) => new Bolus { SyncIdentifier = id, Timestamp = at, Insulin = 1, DataSource = Source }), Source, WriteOrigin.Live),
            db => db.Set<BolusEntity>().CountAsync()),
        ["bolus by pump record id"] = new("bolus",
            (p, ids) => p.Treatments.PublishBolusesAsync(
                Of(ids, (id, at) => new Bolus { LegacyId = $"b{at.Ticks}", PumpRecordId = id, Timestamp = at, Insulin = 1, DataSource = Source }),
                Source, WriteOrigin.Live),
            db => db.Set<BolusEntity>().CountAsync()),
        ["glucose"] = new("entry",
            (p, ids) => p.Glucose.PublishSensorGlucoseAsync(
                Of(ids, (id, at) => new SensorGlucose { LegacyId = id, Timestamp = at, Mgdl = 120, DataSource = Source }), Source, WriteOrigin.Live),
            db => db.Set<SensorGlucoseEntity>().CountAsync()),
        ["device event"] = new("device event",
            (p, ids) => p.Device.PublishDeviceEventsAsync(
                Of(ids, (id, at) => new DeviceEvent { LegacyId = id, Timestamp = at, EventType = DeviceEventType.SiteChange, DataSource = Source }),
                Source, WriteOrigin.Live),
            db => db.Set<DeviceEventEntity>().CountAsync()),
        ["patient device"] = new("patient device",
            (p, ids) => p.Device.PublishPatientDevicesAsync(
                Of(ids, (id, _) => new PatientDevice { Id = Guid.NewGuid(), SerialNumber = id, Manufacturer = "Insulet", Model = "Omnipod" }),
                Source, WriteOrigin.Live),
            db => db.Set<PatientDeviceEntity>().CountAsync()),
        ["profile activation"] = new("profile activation",
            (p, ids) => p.Metadata.PublishProfileActivationsAsync(
                Of(ids, (id, at) => new ProfileActivation { SyncIdentifier = id, Timestamp = at }), Source, WriteOrigin.Live),
            db => db.Set<ProfileActivationEntity>().CountAsync()),
        ["state span"] = new("state span",
            (p, ids) => p.Metadata.PublishStateSpansAsync(
                Of(ids, (id, at) => new StateSpan
                {
                    OriginalId = id,
                    Category = StateSpanCategory.Exercise,
                    State = "Active",
                    StartTimestamp = at,
                    EndTimestamp = at.AddMinutes(5),
                }), Source, WriteOrigin.Live),
            db => db.Set<StateSpanEntity>().CountAsync()),
        ["heart rate"] = new("heart rate",
            (p, ids) => p.Metadata.PublishHeartRatesAsync(
                Of(ids, (id, at) => new HeartRate { SyncIdentifier = id, Timestamp = at, Bpm = 70, DataSource = Source }), Source, WriteOrigin.Live),
            db => db.Set<HeartRateEntity>().CountAsync()),
        ["sleep session"] = new("sleep session",
            (p, ids) => p.Metadata.PublishSleepSessionsAsync(
                Of(ids, (id, at) => new SleepSession { OriginalId = id, StartTime = at, EndTime = at.AddMinutes(5) }), Source),
            db => db.Set<SleepSessionEntity>().CountAsync()),
    };

    public static TheoryData<string> CaseNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task A_record_the_store_refuses_leaves_the_others_of_its_batch(string name)
    {
        var (recordType, publish, stored) = Cases[name];

        var refused = await WithTenantScopeAsync(async services =>
        {
            var publisher = services.GetRequiredService<IConnectorPublisher>();
            (await publish(publisher, ["first", TooLong, "last"])).Should().BeTrue();
            return publisher.Refused;
        });

        refused.Should().Be(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await stored(db)).Should().Be(2);
        var rejected = await db.RejectedUploads.SingleAsync();
        (rejected.RecordType, rejected.Origin, rejected.Occurrences).Should().Be((recordType, Source, 1));
        rejected.Reason.Should().Contain("longer than Nocturne can store");
    }

    [Fact]
    public async Task A_refused_temp_basal_does_not_cost_the_rows_that_the_publish_replaces()
    {
        TempBasal Basal(string id, int minutes) => new()
        {
            LegacyId = id,
            StartTimestamp = At(minutes),
            EndTimestamp = At(minutes + 10),
            Rate = 1,
            Origin = TempBasalOrigin.Algorithm,
            DataSource = Source,
        };
        Task<bool> PublishAsync(params TempBasal[] records) => WithTenantScopeAsync(services =>
            services.GetRequiredService<IConnectorPublisher>().Treatments.PublishTempBasalsAsync(records, Source, WriteOrigin.Live));
        await PublishAsync(Basal("a", 0), Basal("gone", 10), Basal("c", 20), Basal("after", 40));

        (await PublishAsync(Basal("a", 0), Basal("b", 10), Basal("c", 20), Basal(TooLong, 60))).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TempBasalEntity>().OrderBy(t => t.Timestamp).Select(t => t.LegacyId).ToListAsync())
            .Should().Equal(["a", "b", "c", "after"], "only what the stored records span is replaced");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_delivery_stored_in_the_time_of_a_refused_temp_basal_stays(bool sameId)
    {
        TempBasal Basal(string id, int minutes) => new()
        {
            LegacyId = id,
            StartTimestamp = At(minutes),
            EndTimestamp = At(minutes + 10),
            Rate = 1,
            Origin = TempBasalOrigin.Algorithm,
            DataSource = Source,
        };
        Task<bool> PublishAsync(params TempBasal[] records) => WithTenantScopeAsync(services =>
            services.GetRequiredService<IConnectorPublisher>().Treatments.PublishTempBasalsAsync(records, Source, WriteOrigin.Live));
        await PublishAsync(Basal("a", 0), Basal("b", 10), Basal("gone", 20), Basal("d", 30));

        var refused = Basal(sameId ? "b" : TooLong, sameId ? 50 : 12);
        refused.EndTimestamp = refused.StartTimestamp.AddMinutes(5);
        refused.SyncIdentifier = TooLong;
        await PublishAsync(Basal("a", 0), refused, Basal("d", 30));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TempBasalEntity>().OrderBy(t => t.Timestamp).Select(t => t.LegacyId).ToListAsync()).Should().Equal("a", "b", "d");
    }

    [Fact]
    public async Task Refused_carbs_do_not_take_the_place_of_the_entries_they_stand_for()
    {
        CarbIntake Carbs(string id, double grams) => new() { LegacyId = id, Timestamp = At(0), Carbs = grams, DataSource = Source };
        IReadOnlyList<MealEntry> entries = [new("entry", 40, Deleted: false, [new MealBolus(TooLong, NamesCarbs: true, Deleted: false)])];
        Task<bool> PublishAsync(CarbIntake[] records, IReadOnlyList<MealEntry> meal) => WithTenantScopeAsync(services =>
            services.GetRequiredService<IConnectorPublisher>().Treatments.PublishMealCarbsAsync(records, meal, Source, WriteOrigin.Live));
        await PublishAsync([Carbs("entry", 40)], []);

        (await PublishAsync([Carbs(TooLong, 50)], entries)).Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<CarbIntakeEntity>().SingleAsync()).LegacyId.Should().Be("entry");
        (await db.RejectedUploads.SingleAsync()).RecordType.Should().Be("carb intake");
    }

    [Fact]
    public async Task A_changed_dose_with_a_long_key_is_refused_beside_one_that_is_replaced()
    {
        Bolus Dose(string key, double insulin, int minutes) =>
            new() { LegacyId = key, SyncIdentifier = key, Timestamp = At(minutes), Insulin = insulin, DataSource = Source };
        var changed = await WithTenantScopeAsync(async services =>
        {
            var treatments = services.GetRequiredService<IConnectorPublisher>().Treatments;
            await treatments.PublishBolusesAsync([Dose("one", 1, 0), Dose("two", 2, 30)], Source, WriteOrigin.Live);
            return await treatments.ReplaceChangedBolusesAsync(
                [new(["one"], 1, Dose(TooLong, 3, 0)), new(["two"], 2, Dose("two-b", 4, 30))], Source, WriteOrigin.Live);
        });

        changed.Should().Be(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().OrderBy(b => b.Timestamp).Select(b => b.Insulin).ToListAsync()).Should().Equal(1, 4);
        (await db.RejectedUploads.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_device_with_a_long_model_is_stored_with_the_model_cut()
    {
        await WithTenantScopeAsync(services => services.GetRequiredService<IConnectorPublisher>().Device.PublishPatientDevicesAsync(
            [new PatientDevice { Id = Guid.NewGuid(), SerialNumber = "sn", Manufacturer = TooLong, Model = TooLong }], Source, WriteOrigin.Live));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var device = await db.Set<PatientDeviceEntity>().SingleAsync();
        (device.Manufacturer.Length, device.Model.Length).Should().Be((256, 256));
        (await db.RejectedUploads.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Clock_evidence_with_a_long_time_zone_is_kept()
    {
        await WithTenantScopeAsync(services => services.GetRequiredService<IDeviceClockService>().RecordObservationsAsync(
            "glooko",
            [
                new DeviceClockObservation { Source = DeviceClockObservationSource.Profile, ObservedAtUtc = At(0), OffsetMinutes = 60, IsEstimate = true, SampleCount = 1, DeclaredTimezone = TooLong },
                new DeviceClockObservation { Source = DeviceClockObservationSource.UploadBatch, ObservedAtUtc = At(10), OffsetMinutes = 60, IsEstimate = true, SampleCount = 9 },
            ],
            expectedFallbackOffsetHours: 1, correctionsEnabled: true));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<DeviceClockObservationEntity>().OrderBy(o => o.ObservedAt).Select(o => o.DeclaredTimezone).ToListAsync())
            .Should().Equal(TooLong[..64], null);
    }
}
