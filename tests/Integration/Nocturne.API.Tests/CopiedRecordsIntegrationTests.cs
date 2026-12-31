using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What a connector reads of the records it copied, and what its delete of them takes: its own live records that no
/// person edited, for every record type whose deletes it follows.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class CopiedRecordsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.NocturneRemoteConnector;

    private readonly DateTime _t0 = RecordTime.AtMillisecond(DateTime.UtcNow.AddDays(-2));

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "copied-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Copied"), slug, "Copied", true, false);
    }

    private async Task InScopeAsync(TenantContext tenant, Func<IServiceProvider, Task> act)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:copied");
        await act(scope.ServiceProvider);
    }

    /// <summary>Runs <paramref name="edit"/> as a signed-in person's write.</summary>
    private Task AsPersonAsync(TenantContext tenant, Func<IServiceProvider, Task> edit) => AsAsync(tenant, AuthType.SessionCookie, edit);

    private Task AsAsync(TenantContext tenant, AuthType authType, Func<IServiceProvider, Task> edit) => InScopeAsync(tenant, async services =>
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        actor.IsSystem = false;
        actor.SubjectId = Guid.CreateVersion7();
        actor.AuthType = authType.ToString();
        actor.TokenId = authType == AuthType.SessionCookie ? null : Guid.CreateVersion7();
        await edit(services);
    });

    private T Record<T>(string id, double minutes, string source = Source) where T : class, IV4Record, new()
    {
        var record = new T { LegacyId = id, Timestamp = _t0.AddMinutes(minutes), DataSource = source, Device = source };
        switch (record)
        {
            case Bolus bolus: bolus.Insulin = 1 + (minutes / 1000); break;
            case CarbIntake carbs: carbs.Carbs = 10 + minutes; break;
            case BGCheck check: (check.Glucose, check.Units) = (100 + minutes, GlucoseUnit.MgDl); break;
            case BasalInjection injection: injection.Units = 10 + (minutes / 100); break;
            case BolusCalculation calculation: calculation.CarbInput = 10 + minutes; break;
            case SensorGlucose glucose: glucose.Mgdl = 100 + minutes; break;
            case TempBasal temp: (temp.Rate, temp.EndTimestamp) = (1 + (minutes / 1000), temp.StartTimestamp.AddMinutes(30)); break;
            case Note note: note.Text = $"note {id}"; break;
            case DeviceEvent change: change.EventType = DeviceEventType.SiteChange; break;
        }

        return record;
    }

    [Fact]
    public Task Sensor_glucose() => FollowsAsync<SensorGlucose, ISensorGlucoseRepository>(
        (p, r) => p.Glucose.PublishSensorGlucoseAsync(r, Source, WriteOrigin.Live), g => g.Mgdl += 5);

    [Fact]
    public Task Boluses() => FollowsAsync<Bolus, IBolusRepository>(
        (p, r) => p.Treatments.PublishBolusesAsync(r, Source, WriteOrigin.Live), b => b.Insulin += 1);

    [Fact]
    public Task Carb_intakes() => FollowsAsync<CarbIntake, ICarbIntakeRepository>(
        (p, r) => p.Treatments.PublishCarbIntakesAsync(r, Source, WriteOrigin.Live), c => c.Carbs += 5);

    [Fact]
    public Task Blood_glucose_checks() => FollowsAsync<BGCheck, IBGCheckRepository>(
        (p, r) => p.Treatments.PublishBGChecksAsync(r, Source, WriteOrigin.Live), c => c.Glucose += 5);

    [Fact]
    public Task Basal_injections() => FollowsAsync<BasalInjection, IBasalInjectionRepository>(
        (p, r) => p.Treatments.PublishBasalInjectionsAsync(r, Source, WriteOrigin.Live), i => i.Units += 1);

    [Fact]
    public Task Bolus_calculations() => FollowsAsync<BolusCalculation, IBolusCalculationRepository>(
        (p, r) => p.Treatments.PublishBolusCalculationsAsync(r, Source, WriteOrigin.Live), c => c.CarbInput += 5);

    [Fact]
    public Task Notes() => FollowsAsync<Note, INoteRepository>(
        (p, r) => p.Metadata.PublishNotesAsync(r, Source, WriteOrigin.Live), n => n.Text += " changed");

    [Fact]
    public Task Device_events() => FollowsAsync<DeviceEvent, IDeviceEventRepository>(
        (p, r) => p.Device.PublishDeviceEventsAsync(r, Source, WriteOrigin.Live), e => e.Notes = "changed");

    [Fact]
    public Task Temp_basals() => FollowsAsync<TempBasal, ITempBasalRepository>(
        (p, r) => p.Treatments.PublishTempBasalsAsync(r, Source, WriteOrigin.Live, reconcile: false), t => t.Rate += 1);

    [Fact]
    public Task State_spans() => FollowsRowsAsync(
        CopiedRowKind.StateSpan, timed: true,
        (p, id, at) => p.Metadata.PublishStateSpansAsync(
            [new StateSpan { OriginalId = id, Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = at, EndTimestamp = at.AddMinutes(30) }],
            Source, WriteOrigin.Live),
        async (services, row) =>
        {
            var spans = services.GetRequiredService<IStateSpanService>();
            var span = (await spans.GetStateSpanByIdAsync(row.Id.ToString()))!;
            span.EndTimestamp = span.StartTimestamp.AddMinutes(45);
            await spans.UpdateStateSpanAsync(row.Id.ToString(), span, WriteOrigin.Live);
        },
        (services, row) => services.GetRequiredService<IStateSpanService>().DeleteStateSpanAsync(row.Id.ToString(), WriteOrigin.Live));

    [Fact]
    public Task Sleep_sessions() => FollowsRowsAsync(
        CopiedRowKind.SleepSession, timed: true,
        (p, id, at) =>
        {
            var session = new SleepSession { StartTime = at, EndTime = at.AddMinutes(60), DurationMs = 3_600_000 };
            ActivityRouting.KeySleepSession(session, id);
            return p.Metadata.PublishSleepSessionsAsync([session], Source);
        },
        async (services, row) =>
        {
            var sleep = services.GetRequiredService<ISleepService>();
            var session = (await sleep.GetSessionByIdAsync(row.Id))!;
            session.EndTime = session.EndTime.AddMinutes(10);
            await sleep.UpdateSessionAsync(row.Id, session);
        },
        (services, row) => services.GetRequiredService<ISleepService>().DeleteSessionAsync(row.Id));

    [Fact]
    public Task Foods() => FollowsRowsAsync(
        CopiedRowKind.Food, timed: false,
        (p, id, _) => p.Metadata.PublishFoodAsync([new Food { Id = id, Type = "food", Name = $"Food {id}", Carbs = 10, DataSource = Source }], Source, WriteOrigin.Live),
        async (services, row) =>
        {
            var foods = services.GetRequiredService<IFoodService>();
            var food = (await foods.GetFoodByIdAsync(row.Key))!;
            food.Carbs = 12;
            await foods.UpdateFoodAsync(row.Key, food, FoodWriteMode.Native);
        },
        (services, row) => services.GetRequiredService<IFoodService>().DeleteFoodAsync(row.Key));

    [Fact]
    public Task Heart_rates() => FollowsRowsAsync(
        CopiedRowKind.HeartRate, timed: true,
        (p, id, at) => p.Metadata.PublishHeartRatesAsync(
            [new HeartRate { Id = id, Timestamp = at, Bpm = 70, DataSource = Source, SyncIdentifier = $"sync-{id}" }], Source, WriteOrigin.Live),
        edit: null, (services, row) => services.GetRequiredService<IHeartRateService>().DeleteHeartRateAsync(row.Key));

    [Fact]
    public Task Step_counts() => FollowsRowsAsync(
        CopiedRowKind.StepCount, timed: true,
        (p, id, at) => p.Metadata.PublishStepCountsAsync(
            [new StepCount { Id = id, Timestamp = at, Metric = 70, DataSource = Source }], Source, WriteOrigin.Live),
        edit: null, (services, row) => services.GetRequiredService<IStepCountService>().DeleteStepCountAsync(row.Key));

    [Fact]
    public Task Device_statuses() => FollowsRowsAsync(
        CopiedRowKind.DeviceStatus, timed: true,
        (p, id, at) => p.Device.PublishDeviceStatusAsync(
            [new DeviceStatus { Id = id, Mills = at.ToMills(), CreatedAt = IsoTimestamp.Format(at), Device = "loop", Uploader = new UploaderStatus { Battery = 80 } }],
            Source, WriteOrigin.Live),
        edit: null, (services, row) => services.GetRequiredService<IDeviceStatusService>().DeleteDeviceStatusAsync(row.Key));

    /// <summary>A mirror cannot prove that a profile switch was deleted, so it only reads them.</summary>
    [Fact]
    public async Task Profile_switches()
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7().ToString())];
        Task PublishAsync() => InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Metadata.PublishProfileActivationsAsync(
                [.. ids.Select((id, i) => new ProfileActivation { SyncIdentifier = id, StartTimestamp = _t0.AddMinutes(100 * i), BaseProfileName = $"P{i}" })],
                Source, WriteOrigin.Live)).Should().BeTrue());
        await PublishAsync();

        await AsPersonAsync(tenant, async services =>
        {
            var activations = services.GetRequiredService<IProfileActivationRepository>();
            var deleted = await activations.FindBySyncIdentifierAsync(Source, ids[1]);
            await activations.DeleteAsync(deleted!.Id, WriteOrigin.Live);
        });
        await PublishAsync();

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            const CopiedRowKind Kind = CopiedRowKind.ProfileActivation;
            (await copied.GetRowsAsync(Kind, Source, _t0, _t0.AddMinutes(200))).Select(row => (row.Key, row.At, row.EditedByPerson))
                .Should().BeEquivalentTo([(ids[0], _t0, false), (ids[2], _t0.AddMinutes(200), false)]);
            (await copied.GetRowsAsync(Kind, Source, _t0.AddMinutes(1), _t0.AddMinutes(200))).Select(row => row.Key).Should().Equal(ids[2]);
            (await copied.GetRowsAsync(Kind, "another-source", _t0, _t0.AddMinutes(200))).Should().BeEmpty();
            (await copied.GetHeldRowsAsync(Kind, Source, [.. ids, Guid.NewGuid().ToString()])).Should().BeEquivalentTo([ids[0], ids[2]]);
            (await copied.GetRowsChangedByPersonAsync(Kind, Source, _t0, _t0.AddMinutes(200)))
                .Select(row => (row.Key, row.At)).Should().Equal((ids[1], _t0.AddMinutes(100)));
            (await copied.GetRowsChangedByPersonAsync(Kind, Source, _t0.AddMinutes(150), _t0.AddMinutes(200))).Should().BeEmpty();
        });
    }

    /// <summary>
    /// A status from before the newest one says that the pump was suspended, an override ran and the battery was low. None of
    /// that is so now.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_late_device_status_changes_nothing_that_is_current(WriteOrigin origin)
    {
        var tenant = await NewTenantAsync();
        DeviceStatus Status(double minutes, bool then) => new()
        {
            Id = Guid.CreateVersion7().ToString(),
            Mills = _t0.AddMinutes(minutes).ToMills(),
            CreatedAt = IsoTimestamp.Format(_t0.AddMinutes(minutes)),
            Device = "loop://phone",
            Loop = new LoopStatus { Timestamp = IsoTimestamp.Format(_t0.AddMinutes(minutes)), Iob = new LoopIob { Iob = then ? 4 : 1 } },
            Uploader = new UploaderStatus { Battery = then ? 5 : 80 },
            Override = new OverrideStatus { Active = then, Name = then ? "Run" : null, Timestamp = IsoTimestamp.Format(_t0.AddMinutes(minutes)) },
            Pump = new PumpStatus
            {
                Clock = IsoTimestamp.Format(_t0.AddMinutes(minutes)),
                Reservoir = then ? 3 : 150,
                Status = new PumpStatusDetails { Suspended = then, Status = then ? "suspended" : "normal" },
            },
        };
        Task PublishAsync(Func<IDevicePublisher, Task> publish) =>
            InScopeAsync(tenant, services => publish(services.GetRequiredService<IConnectorPublisher>().Device));
        await PublishAsync(async device => (await device.PublishDeviceStatusAsync([Status(0, then: false)], Source, WriteOrigin.Live)).Should().BeTrue());
        await PublishAsync(async device => (await device.PublishDeviceStatusAsync([Status(100, then: false)], Source, WriteOrigin.Live)).Should().BeTrue());

        var late = Status(50, then: true);
        await PublishAsync(async device => (await device.PublishRecentDeviceStatusAsync([late], Source, origin)).Should().Be(1));

        await InScopeAsync(tenant, async services =>
        {
            var pump = await services.GetRequiredService<IPumpSnapshotRepository>().GetLatestAsync(asOf: null);
            (pump!.Reservoir, pump.Suspended).Should().Be((150, false));
            (await services.GetRequiredService<IUploaderSnapshotRepository>().GetLatestWithUploaderAsync(_t0))!.Battery.Should().Be(80);
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            (await db.ApsSnapshots.OrderByDescending(aps => aps.Timestamp).FirstAsync()).Iob.Should().Be(1);
            var spans = await db.StateSpans.Where(span => span.StartTimestamp <= _t0.AddMinutes(100)
                && (span.EndTimestamp == null || span.EndTimestamp > _t0.AddMinutes(100))).Select(span => $"{span.Category} {span.State}").ToListAsync();
            spans.Should().NotContain(state => state.Contains("Suspended") || state.StartsWith("Override"));
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetHeldRowsAsync(CopiedRowKind.DeviceStatus, Source, [late.Id!]))
                .Should().ContainSingle("the status itself is stored");
        });

        await AsPersonAsync(tenant, services => services.GetRequiredService<IDeviceStatusService>().DeleteDeviceStatusAsync(late.Id!));
        await PublishAsync(async device => (await device.PublishRecentDeviceStatusAsync([late], Source, origin)).Should().Be(0, "a person deleted it"));
    }

    /// <summary>A write of the food whose events or send upstream are under way then ends with the delete.</summary>
    [Fact]
    public async Task ADeletedFood_IsNotedForAWriteThatOverlapsTheDelete()
    {
        var tenant = await NewTenantAsync();
        const string id = "65f0000000000000000000d2";
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata.PublishFoodAsync(
            [new Food { Id = id, Type = "food", Name = "Oats", Carbs = 10, DataSource = Source }], Source, WriteOrigin.Live));
        await using var overlapping = TenantJobScope.Open(Fixture.Services, tenant, "test:copied");
        var writes = overlapping.ServiceProvider.GetRequiredService<ServedDocuments>();

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteRowsAsync(CopiedRowKind.Food, Source, [id])).Should().Be(1));

        var told = new List<(string, object?)>();
        await writes.CorrectAsync(typeof(Food), [id], (food, now) =>
        {
            told.Add((food, now));
            return Task.CompletedTask;
        });
        told.Should().Equal((id, null));
    }

    /// <summary>Copies four rows, of which a person edits the second and deletes the third, then deletes them all as the connector does.</summary>
    private async Task FollowsRowsAsync(
        CopiedRowKind kind, bool timed, Func<IConnectorPublisher, string, DateTime, Task<bool>> publish,
        Func<IServiceProvider, CopiedRow, Task>? edit, Func<IServiceProvider, CopiedRow, Task> delete)
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7().ToString()), "65f0000000000000000000d1"];
        async Task PublishAsync(string id) => await InScopeAsync(tenant, async services =>
            (await publish(services.GetRequiredService<IConnectorPublisher>(), id, _t0.AddMinutes(100 * Array.IndexOf(ids, id)))).Should().BeTrue());
        async Task<IReadOnlyList<CopiedRow>> StoredAsync(string source = Source, double from = 0, double to = 300)
        {
            IReadOnlyList<CopiedRow> rows = [];
            await InScopeAsync(tenant, async services => rows = await services.GetRequiredService<IConnectorPublisher>().Copied
                .GetRowsAsync(kind, source, _t0.AddMinutes(from), _t0.AddMinutes(to)));
            return rows;
        }

        foreach (var id in ids)
            await PublishAsync(id);
        var stored = (await StoredAsync()).ToDictionary(row => row.Key);
        stored.Keys.Should().BeEquivalentTo(ids);
        if (timed)
        {
            stored.Values.Select(row => row.At).Order().Should().Equal(ids.Select((_, i) => _t0.AddMinutes(100 * i)));
            (await StoredAsync(from: 50, to: 200)).Select(row => row.Key).Should().BeEquivalentTo([ids[1], ids[2]]);
        }

        await AsPersonAsync(tenant, async services =>
        {
            if (edit is not null)
                await edit(services, stored[ids[1]]);
            await delete(services, stored[ids[2]]);
        });
        (await StoredAsync()).Where(row => row.EditedByPerson).Select(row => row.Key).Should().Equal(edit is null ? [] : [ids[1]]);
        (await StoredAsync("another-source")).Should().BeEmpty();
        if (kind == CopiedRowKind.DeviceStatus)
            await InScopeAsync(tenant, async services => (await services.GetRequiredService<IConnectorPublisher>().Copied
                .GetRowsChangedByPersonAsync(kind, Source, _t0, _t0.AddMinutes(300))).Should().BeEmpty());
        if (kind is CopiedRowKind.StateSpan or CopiedRowKind.SleepSession)
            await InScopeAsync(tenant, async services =>
            {
                var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
                (await copied.GetRowsChangedByPersonAsync(kind, Source, _t0, _t0.AddMinutes(300)))
                    .Select(row => (row.Key, row.At)).Should().BeEquivalentTo([(ids[1], _t0.AddMinutes(100)), (ids[2], _t0.AddMinutes(200))]);
                (await copied.GetRowsChangedByPersonAsync(kind, Source, _t0.AddMinutes(150), _t0.AddMinutes(300)))
                    .Select(row => row.Key).Should().Equal(ids[2]);
                (await copied.GetRowsChangedByPersonAsync(kind, "another-source", _t0, _t0.AddMinutes(300))).Should().BeEmpty();
            });

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetHeldRowsAsync(kind, Source, [.. ids, Guid.NewGuid().ToString()])).Should().BeEquivalentTo([ids[0], ids[1], ids[3]]);
            (await copied.DeleteRowsAsync(kind, "another-source", ids)).Should().Be(0);
            (await copied.DeleteRowsAsync(kind, Source, ids)).Should().Be(edit is null ? 3 : 2);
        });
        (await StoredAsync()).Select(row => row.Key).Should().Equal(edit is null ? [] : [ids[1]]);
        if (kind is CopiedRowKind.StateSpan or CopiedRowKind.SleepSession)
            await InScopeAsync(tenant, async services => (await services.GetRequiredService<IConnectorPublisher>().Copied
                    .GetRowsChangedByPersonAsync(kind, Source, _t0, _t0.AddMinutes(300)))
                .Select(row => row.Key).Should().BeEquivalentTo([ids[1], ids[2]], "what the connector deleted is no change of a person"));

        foreach (var id in ids)
            await PublishAsync(id);
        (await StoredAsync()).Select(row => row.Key).Should().BeEquivalentTo(
            ids.Where(id => id != ids[2]), "what the connector deleted can come back");
    }

    /// <summary>
    /// The mirror also has its own record of an override it copied. The copy goes when the remote deletes it, and the
    /// mirror's own record stays and stands for the override.
    /// </summary>
    [Theory]
    [InlineData("aaps", false)]
    [InlineData(DataSources.NightscoutConnector, true)]
    public async Task Another_sources_record_of_a_deleted_span_stays(string another, bool copyWasShown)
    {
        var tenant = await NewTenantAsync();
        await InScopeAsync(tenant, async services =>
        {
            var publisher = services.GetRequiredService<IConnectorPublisher>();
            foreach (var (id, source) in new[] { ("copy", Source), ("own", another) })
                (await publisher.Metadata.PublishStateSpansAsync(
                    [new StateSpan { OriginalId = id, Category = StateSpanCategory.Override, State = "Custom", StartTimestamp = _t0, EndTimestamp = _t0.AddMinutes(30) }],
                    source, WriteOrigin.Live)).Should().BeTrue();
        });

        var told = new List<RecordTypeChange>();
        await InScopeAsync(tenant, async services =>
        {
            await using (var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync())
                (await db.StateSpans.Where(s => s.IsDuplicate).Select(s => s.LegacyId).ToListAsync())
                    .Should().Equal([copyWasShown ? "own" : "copy"], "the two are one override");
            var changes = new Mock<IRecordChangePublisher>();
            changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
                .Callback((RecordsChanged batch, CancellationToken _) => told.AddRange(batch.Changes))
                .Returns(Task.CompletedTask);
            var rows = ActivatorUtilities.CreateInstance<CopiedRowRepository>(services, changes.Object);
            (await rows.DeleteUneditedAsync(CopiedRowKind.StateSpan, Source, ["copy"], auditedSince: null)).Should().ContainSingle();
        });

        told.SelectMany(change => change.Deleted).OfType<StateSpan>().Select(span => span.OriginalId).Should().Equal("copy");
        told.SelectMany(change => change.Updated).OfType<StateSpan>().Select(span => span.OriginalId)
            .Should().Equal(copyWasShown ? ["own"] : [], "clients are told of the record that now stands for the override");

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IStateSpanService>().GetStateSpansKeyedAsync(["copy", "own"]))
                .Select(span => span.OriginalId).Should().Equal("own"));
    }

    [Fact]
    public async Task A_span_a_person_changed_is_given_with_the_time_and_category_it_was_copied_with()
    {
        var tenant = await NewTenantAsync();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata.PublishStateSpansAsync(
            [new StateSpan { OriginalId = "moved", Category = StateSpanCategory.Exercise, State = "Active", StartTimestamp = _t0, EndTimestamp = _t0.AddMinutes(30) }],
            Source, WriteOrigin.Live));
        foreach (var hours in new[] { 5, 9 })
            await AsPersonAsync(tenant, async services =>
            {
                var spans = services.GetRequiredService<IStateSpanService>();
                var span = (await spans.GetStateSpansKeyedAsync(["moved"])).Should().ContainSingle().Subject;
                (span.StartTimestamp, span.EndTimestamp) = (_t0.AddHours(hours), _t0.AddHours(hours + 1));
                span.Category = hours == 5 ? StateSpanCategory.Illness : StateSpanCategory.Travel;
                await spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live);
            });

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            var row = (await copied.GetRowsChangedByPersonAsync(CopiedRowKind.StateSpan, Source, _t0.AddMinutes(-10), _t0.AddMinutes(10)))
                .Should().ContainSingle().Subject;
            (row.Key, row.At, row.Category).Should().Be(("moved", _t0, StateSpanCategory.Exercise));
            (await copied.GetRowsChangedByPersonAsync(CopiedRowKind.StateSpan, Source, _t0.AddHours(8), _t0.AddHours(10))).Should().BeEmpty();
        });
    }

    /// <summary>A time a person changed is given with the time the record was stored, and another edit is not.</summary>
    [Fact]
    public async Task A_moved_dose_is_told_from_one_whose_amount_changed()
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7().ToString())];
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusesAsync(ids.Select((id, i) => Record<Bolus>(id, 100 * i)).ToList(), Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBolusRepository>();
            foreach (var (id, change) in new (string, Action<Bolus>)[] { (ids[0], b => b.Timestamp = b.Timestamp.AddHours(3)), (ids[1], b => b.Insulin += 1) })
            {
                var stored = (await repository.GetByLegacyIdAsync(id))!;
                change(stored);
                await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            }
        });

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetMovedByPersonAsync<Bolus>(Source, DateTime.UtcNow.AddHours(-1))).Should().Equal(
                new Dictionary<string, DateTime> { [ids[0]] = _t0 });
            (await copied.GetMovedByPersonAsync<Bolus>(Source, DateTime.UtcNow.AddHours(1))).Should().BeEmpty();
            (await copied.GetMovedByPersonAsync<Bolus>("another-source", DateTime.UtcNow.AddHours(-1))).Should().BeEmpty();
        });
    }

    /// <summary>The move of an injection from before its table marked edits is only in the audit log.</summary>
    [Fact]
    public async Task An_injection_moved_before_its_table_marked_edits_is_told()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBasalInjectionsAsync([Record<BasalInjection>(id, 0)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBasalInjectionRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            stored.Timestamp = stored.Timestamp.AddHours(3);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
        {
            await using var db = await services.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            (await db.Database.ExecuteSqlAsync($"UPDATE basal_injections SET edited_fields = NULL WHERE legacy_id = {id}")).Should().Be(1);

            (await services.GetRequiredService<IConnectorPublisher>().Copied
                .GetMovedByPersonAsync<BasalInjection>(Source, DateTime.UtcNow.AddHours(-1))).Should().Equal(
                new Dictionary<string, DateTime> { [id] = _t0 });
        });
    }

    private async Task FollowsAsync<T, TRepository>(
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish, Action<T> edit)
        where T : class, IV4Record, new()
        where TRepository : class, ILegacyKeyedRepository<T>
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7().ToString())];
        var (plain, edited, rewritten, deletedByPerson, reappearing) = (ids[0], ids[1], ids[2], ids[3], ids[4]);
        Task PublishAsync(params string[] sent) => InScopeAsync(tenant, async services =>
            (await publish(
                services.GetRequiredService<IConnectorPublisher>(),
                sent.Select(id => Record<T>(id, 100 * Array.IndexOf(ids, id))).ToList())).Should().BeTrue());

        await PublishAsync(ids);
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            edit(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            await repository.DeleteByLegacyIdAsync(deletedByPerson, WriteOrigin.Live);
        });
        // An app's own write is no person's edit.
        await AsAsync(tenant, AuthType.DirectGrant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(rewritten))!;
            edit(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;

            (await copied.GetNewestAsync<T>(Source, null, 10)).Should().Equal(
                new CopiedRecord(reappearing, _t0.AddMinutes(400), false),
                new CopiedRecord(rewritten, _t0.AddMinutes(200), false),
                new CopiedRecord(edited, _t0.AddMinutes(100), true),
                new CopiedRecord(plain, _t0, false));
            (await copied.GetNewestAsync<T>(Source, _t0.AddMinutes(200), 2)).Select(r => r.LegacyId).Should().Equal(rewritten, edited);
            (await copied.GetNewestAsync<T>("another-source", null, 10)).Should().BeEmpty();
            (await copied.GetChangedByPersonAsync<T>(Source, _t0, _t0.AddMinutes(400))).Should().Equal(
                new Dictionary<string, DateTime> { [edited] = _t0.AddMinutes(100), [deletedByPerson] = _t0.AddMinutes(300) });
            (await copied.GetChangedByPersonAsync<T>(Source, _t0, _t0.AddMinutes(299))).Keys.Should().Equal(edited);
            var held = await copied.GetHeldAsync<T>([.. ids, "unknown"]);
            held.Held.Should().BeEquivalentTo(ids);

            (await copied.DeleteAsync<T>("another-source", ids)).Should().Be(0);
            (await copied.DeleteAsync<T>(Source, ids)).Should().Be(3);
            (await copied.GetNewestAsync<T>(Source, null, 10)).Select(r => r.LegacyId).Should().Equal(edited);
        });

        await PublishAsync(reappearing, deletedByPerson);

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetNewestAsync<T>(Source, null, 10))
                .Select(r => r.LegacyId).Should().Equal(reappearing, edited));
    }

    /// <summary>The remote says another value and time for each record: the person's value stays, the rest follows.</summary>
    [Fact]
    public async Task A_correction_leaves_the_field_a_person_edited()
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7().ToString())];
        CarbIntake[] Served(double more, double later) => [.. ids.Select((id, i) =>
        {
            var carbs = Record<CarbIntake>(id, (100 * i) + later);
            (carbs.Carbs, carbs.FatGrams) = (40 + more, 5 + more);
            return carbs;
        })];
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishCarbIntakesAsync(Served(0, 0), Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ICarbIntakeRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            stored.Carbs = 42;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            await repository.DeleteByLegacyIdAsync(ids[2], WriteOrigin.Live);
        });

        for (var i = 0; i < 2; i++)
            await InScopeAsync(tenant, async services =>
                (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(Served(5, 1), Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<ICarbIntakeRepository>().GetByLegacyIdsAsync(ids))
                .OrderBy(c => c.Timestamp).Select(c => (c.LegacyId, c.Carbs, c.FatGrams, c.Timestamp)).Should().Equal(
                    (ids[0], 45d, 10d, _t0.AddMinutes(1)), (ids[1], 42d, 10d, _t0.AddMinutes(101))));
    }

    /// <summary>A person saves an edit while the delete is under way, which waits for it and then leaves the record.</summary>
    [Fact]
    public async Task A_delete_that_meets_an_edit_being_saved_leaves_the_record()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));

        await using var connection = await OpenPostgresAsync();
        await using var edit = await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = edit;
            command.CommandText = "UPDATE boluses SET edited_fields = 'Insulin' WHERE legacy_id = @id AND tenant_id = @tenant";
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("tenant", tenant.TenantId);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var deleted = -1;
        var delete = InScopeAsync(tenant, async services =>
            deleted = await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<Bolus>(Source, [id]));
        await Task.WhenAny(delete, Task.Delay(TimeSpan.FromSeconds(1)));
        delete.IsCompleted.Should().BeFalse("the edit holds the row");
        await edit.CommitAsync();
        await delete;

        deleted.Should().Be(0);
    }

    /// <summary>A calculation whose edits are all marked follows its source in the rest. One with an edit from before the marks stays whole.</summary>
    [Theory]
    [InlineData("CarbInput", 1)]
    [InlineData("PreBolus", 0)]
    [InlineData(null, 0)]
    public async Task A_correction_leaves_a_bolus_calculation_a_person_edited(string? marked, int movedBy)
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 2).Select(_ => Guid.CreateVersion7().ToString())];
        BolusCalculation[] Served(double carbs, double later) => [.. ids.Select((id, i) =>
        {
            var calculation = Record<BolusCalculation>(id, (100 * i) + later);
            calculation.CarbInput = carbs;
            return calculation;
        })];
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusCalculationsAsync(Served(12, 0), Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBolusCalculationRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            stored.CarbInput = 14;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.BolusCalculations.Where(c => c.LegacyId == ids[1])
                .ExecuteUpdateAsync(c => c.SetProperty(e => e.EditedFields, marked == null ? null : new[] { marked }));

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(Served(10, 1), Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IBolusCalculationRepository>().GetByLegacyIdsAsync(ids))
                .OrderBy(c => c.Timestamp).Select(c => (c.CarbInput, c.Timestamp)).Should().Equal(
                    (10d, _t0.AddMinutes(1)), (14d, _t0.AddMinutes(100 + movedBy))));
    }

    /// <summary>
    /// An edit from before injections marked them has no mark, though a later one of another field has. One whose edits are
    /// all marked follows its source in the rest.
    /// </summary>
    [Theory]
    [InlineData("Units", 5)]
    [InlineData("Notes", 0)]
    [InlineData(null, 0)]
    public async Task A_correction_leaves_a_basal_injection_a_person_edited(string? marked, int movedBy)
    {
        var tenant = await NewTenantAsync();
        string id = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBasalInjectionsAsync([Record<BasalInjection>(id, 0), Record<BasalInjection>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBasalInjectionRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            stored.Units = 14;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.BasalInjections.Where(i => i.LegacyId == id).ExecuteUpdateAsync(i => i.SetProperty(e => e.EditedFields, marked == null ? null : new[] { marked }));

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(
                [Record<BasalInjection>(id, 5), Record<BasalInjection>(beside, 105)], Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
        {
            var stored = (await services.GetRequiredService<IBasalInjectionRepository>().GetByLegacyIdAsync(id))!;
            (stored.Units, stored.Timestamp).Should().Be((14, _t0.AddMinutes(movedBy)));
            (await services.GetRequiredService<IBasalInjectionRepository>().GetByLegacyIdAsync(beside))!.Timestamp.Should().Be(_t0.AddMinutes(105));
            (await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<BasalInjection>(Source, [id])).Should().Be(0);
        });
    }

    [Fact]
    public async Task A_correction_leaves_a_note_a_person_edited_before_notes_marked_it()
    {
        var tenant = await NewTenantAsync();
        string edited = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishNotesAsync([Record<Note>(edited, 0), Record<Note>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<INoteRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            stored.Text = "mine";
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.Notes.ExecuteUpdateAsync(n => n.SetProperty(e => e.EditedFields, (string[]?)null));

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.CorrectAsync(
                [Record<Note>(edited, 5), Record<Note>(beside, 105)], Source)).Should().BeTrue());

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<INoteRepository>().GetByLegacyIdsAsync([edited, beside]))
                .OrderBy(n => n.Timestamp).Select(n => (n.Text, n.Timestamp)).Should().Equal(
                    ("mine", _t0), ($"note {beside}", _t0.AddMinutes(105))));
    }

    /// <summary>An edit from before temp basals marked them, still in the audit log or out of it: its rate and its time both stay.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_correction_and_a_delete_leave_a_temp_basal_a_person_edited_before_it_was_marked(bool logged)
    {
        var tenant = await NewTenantAsync();
        string edited = Guid.CreateVersion7().ToString(), beside = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(edited, 0), Record<TempBasal>(beside, 100)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(edited))!;
            stored.Rate = 0.5;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
        {
            await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.EditedFields, (string[]?)null));
            if (!logged)
            {
                await db.MutationAuditLog.ExecuteDeleteAsync();
                await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.SysCreatedAt, e => e.SysCreatedAt.AddDays(-100)));
                await db.TempBasals.Where(t => t.LegacyId == beside).ExecuteUpdateAsync(t => t.SetProperty(e => e.SysUpdatedAt, e => e.SysCreatedAt));
            }
        }

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([edited, beside, "unknown"], Source)).Should().Equal(edited);
            (await copied.CorrectAsync([Record<TempBasal>(edited, 5), Record<TempBasal>(beside, 105)], Source)).Should().BeTrue();
            (await copied.DeleteAsync<TempBasal>(Source, [edited])).Should().Be(0);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdsAsync([edited, beside]))
                .OrderBy(t => t.StartTimestamp).Select(t => (t.Rate, t.StartTimestamp)).Should().Equal(
                    (0.5, _t0), (1.105, _t0.AddMinutes(105))));
    }

    /// <summary>The remote ends the temp basal early: the rate stays the person's, and no insulin counts after the end.</summary>
    [Fact]
    public async Task A_temp_basal_whose_rate_a_person_marked_takes_the_end_of_its_source()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(id, 0)], Source, WriteOrigin.Live));
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.TempBasals.ExecuteUpdateAsync(t => t.SetProperty(e => e.ScheduledRate, 0.8).SetProperty(e => e.ReportedPercent, 120));
        // The v4 edit sends the rate without the scheduled one, which clears it, and that is no edit.
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            (stored.Rate, stored.ScheduledRate) = (0.5, null);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });
        var ended = Record<TempBasal>(id, 0);
        ended.EndTimestamp = _t0.AddMinutes(10);

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([id], Source)).Should().BeEmpty();
            (await copied.CorrectAsync([ended], Source)).Should().BeTrue();
            var stored = (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdAsync(id))!;
            (stored.Rate, stored.EndTimestamp).Should().Be((0.5, _t0.AddMinutes(10)));
            (await copied.DeleteAsync<TempBasal>(Source, [id])).Should().Be(0);
        });
    }

    /// <summary>
    /// A pump that a sync copies, or that a person adds, is linked to the temp basals it explains, old ones too. That is no
    /// edit of them, so they still follow the remote.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_that_a_pump_was_linked_to_counts_as_nobodys_edit(bool byPerson)
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync([Record<TempBasal>(id, 0)], Source, WriteOrigin.Live));
        var pump = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
        {
            db.PatientDevices.Add(new PatientDeviceEntity { Id = pump, TenantId = tenant.TenantId });
            await db.SaveChangesAsync();
            if (!byPerson)
                await db.TempBasals.ExecuteUpdateAsync(t => t
                    .SetProperty(e => e.SysUpdatedAt, e => e.SysCreatedAt.AddDays(-100)).SetProperty(e => e.SysCreatedAt, e => e.SysCreatedAt.AddDays(-100)));
        }

        async Task LinkAsync(IServiceProvider services)
        {
            var repository = services.GetRequiredService<ITempBasalRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            (await repository.SetPatientDeviceIdsAsync(new Dictionary<Guid, Guid> { [stored.Id] = pump })).Should().BePositive();
        }
        await (byPerson ? AsPersonAsync(tenant, LinkAsync) : InScopeAsync(tenant, LinkAsync));

        await InScopeAsync(tenant, async services =>
        {
            (await services.GetRequiredService<ITempBasalRepository>().GetByLegacyIdAsync(id))!.PatientDeviceId.Should().Be(pump);
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetLeftWholeAsync<TempBasal>([id], Source)).Should().BeEmpty();
            (await copied.GetNewestAsync<TempBasal>(Source, null, 1)).Should().ContainSingle().Which.EditedByPerson.Should().BeFalse();
            (await copied.DeleteAsync<TempBasal>(Source, [id])).Should().Be(1);
        });
    }

    [Fact]
    public async Task A_bolus_says_itself_what_a_person_edited_so_none_is_left_whole()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));
        await AsPersonAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<IBolusRepository>();
            var stored = (await repository.GetByLegacyIdAsync(id))!;
            stored.Insulin = 2;
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
        });

        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetLeftWholeAsync<Bolus>([id], Source)).Should().BeEmpty());
    }

    /// <summary>A mark outlives the log that recorded the edit.</summary>
    [Fact]
    public async Task A_note_with_a_mark_counts_as_edited_when_the_audit_log_no_longer_holds_the_edit()
    {
        var tenant = await NewTenantAsync();
        var id = Guid.CreateVersion7().ToString();
        await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishNotesAsync([Record<Note>(id, 0)], Source, WriteOrigin.Live));
        await using (var db = Fixture.CreateDbContext(tenant.TenantId))
            await db.Notes.ExecuteUpdateAsync(n => n.SetProperty(e => e.EditedFields, new[] { "Text" }));

        await InScopeAsync(tenant, async services =>
        {
            var copied = services.GetRequiredService<IConnectorPublisher>().Copied;
            (await copied.GetNewestAsync<Note>(Source, null, 10)).Should().ContainSingle().Which.EditedByPerson.Should().BeTrue();
            (await copied.DeleteAsync<Note>(Source, [id])).Should().Be(0);
        });
    }

    /// <summary>Once the audit log is purged past it, nothing tells a person's edit without a mark from any other change.</summary>
    [Fact]
    public Task A_calculation_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<BolusCalculation, IBolusCalculationRepository>(
            (p, r) => p.Treatments.PublishBolusCalculationsAsync(r, Source, WriteOrigin.Live), c => c.CarbInput += 5);

    [Fact]
    public Task A_note_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<Note, INoteRepository>(
            (p, r) => p.Metadata.PublishNotesAsync(r, Source, WriteOrigin.Live), n => n.Text += " changed");

    [Fact]
    public Task A_basal_injection_changed_before_what_the_audit_log_still_holds_counts_as_edited() =>
        CountsAsEditedOnceTheLogIsPurgedAsync<BasalInjection, IBasalInjectionRepository>(
            (p, r) => p.Treatments.PublishBasalInjectionsAsync(r, Source, WriteOrigin.Live), i => i.Units += 1);

    private async Task CountsAsEditedOnceTheLogIsPurgedAsync<T, TRepository>(
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish, Action<T> change)
        where T : class, IV4Record, new()
        where TRepository : class, ILegacyKeyedRepository<T>
    {
        var tenant = await NewTenantAsync();
        string[] ids = [.. Enumerable.Range(0, 2).Select(_ => Guid.CreateVersion7().ToString())];
        await InScopeAsync(tenant, services => publish(
            services.GetRequiredService<IConnectorPublisher>(), [Record<T>(ids[0], 0), Record<T>(ids[1], 1)]));
        await InScopeAsync(tenant, async services =>
        {
            var repository = services.GetRequiredService<TRepository>();
            var stored = (await repository.GetByLegacyIdAsync(ids[1]))!;
            change(stored);
            await repository.UpdateAsync(stored.Id, stored, WriteOrigin.Live);

            var purgedSince = DateTime.UtcNow.AddMinutes(1);
            (await repository.GetNewestCopiedAsync(Source, null, 10, purgedSince)).Select(r => r.EditedByPerson).Should().Equal(true, false);
            (await repository.GetNewestCopiedAsync(Source, null, 10, null)).Select(r => r.EditedByPerson).Should().Equal(false, false);
            (await repository.DeleteUneditedFromSourceAsync(Source, ids, purgedSince, WriteOrigin.Live)).Should().Be(1);
        });
    }

    [Fact]
    public async Task One_tenants_delete_leaves_anothers_copy_of_the_same_record()
    {
        var (mine, other) = (await NewTenantAsync(), await NewTenantAsync());
        var id = Guid.CreateVersion7().ToString();
        foreach (var tenant in new[] { mine, other })
            await InScopeAsync(tenant, services => services.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishBolusesAsync([Record<Bolus>(id, 0)], Source, WriteOrigin.Live));

        await InScopeAsync(mine, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.DeleteAsync<Bolus>(Source, [id])).Should().Be(1));

        await InScopeAsync(other, async services =>
            (await services.GetRequiredService<IConnectorPublisher>().Copied.GetNewestAsync<Bolus>(Source, null, 10)).Should().ContainSingle());
    }
}
