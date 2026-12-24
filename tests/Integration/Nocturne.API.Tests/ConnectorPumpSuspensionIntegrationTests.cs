using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The suspends and resumes a connector publishes as device events open and end the pump suspensions treatments do,
/// through the same fold: once however often they are sent, beside a treatment's of the same pump, and at the times
/// the connector moves them to.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ConnectorPumpSuspensionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.TConnectSyncConnector;
    private const DeviceEventType Suspend = DeviceEventType.PumpSuspend;
    private const DeviceEventType Resume = DeviceEventType.PumpResume;

    private readonly DateTime _t0 = RecordTime.AtMillisecond(DateTime.UtcNow.AddDays(-3));

    private DateTime At(double minutes) => _t0.AddMinutes(minutes);

    private DeviceEvent Event(string id, DeviceEventType type, double minutes, string source = Source, bool syncKeyed = true) => new()
    {
        EventType = type,
        Timestamp = At(minutes),
        LegacyId = id,
        SyncIdentifier = syncKeyed ? id : null,
        DataSource = source,
        Device = source,
    };

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "conn-fold-" + Guid.NewGuid().ToString("N")[..8];
        return new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Connector fold"), slug, "Connector fold", true, false);
    }

    private async Task InScopeAsync(TenantContext tenant, Func<IServiceProvider, Task> act)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:connector");
        await act(scope.ServiceProvider);
    }

    private Task PublishAsync(TenantContext tenant, params DeviceEvent[] events) => InScopeAsync(tenant, async services =>
        (await services.GetRequiredService<IConnectorPublisher>().Device
            .PublishDeviceEventsAsync(events, events[0].DataSource!, WriteOrigin.Live)).Should().BeTrue());

    private Task RedateAsync(TenantContext tenant, params DeviceEvent[] events) => InScopeAsync(tenant, async services =>
        (await services.GetRequiredService<IConnectorPublisher>().Device.RedateDeviceEventsAsync(events, Source)).Should().BeTrue());

    private Task StoreTreatmentAsync(TenantContext tenant, string eventType, double minutes) => InScopeAsync(tenant, services =>
        services.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
            [
                new Treatment
                {
                    Id = "tx" + Guid.NewGuid().ToString("N")[..20], EventType = eventType, EnteredBy = "AndroidAPS",
                    Mills = new DateTimeOffset(At(minutes)).ToUnixTimeMilliseconds(),
                },
            ],
            WriteOrigin.Live, default));

    /// <summary>Edits the tenant's one suspension as a person does, by its id.</summary>
    private Task EditAsync(TenantContext tenant, Action<StateSpan> edit) => InScopeAsync(tenant, async services =>
    {
        var spans = services.GetRequiredService<IStateSpanRepository>();
        var span = (await spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        edit(span);
        (await spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
    });

    private sealed record Row(Guid Id, string Key, string? Source, double Start, double? End);

    /// <summary>The live suspensions a read shows, by start, in minutes from the first.</summary>
    private async Task<List<Row>> RowsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT id, original_id, source, start_timestamp, end_timestamp FROM state_spans
            WHERE tenant_id = @tenant AND deleted_at IS NULL AND NOT is_duplicate AND category = 'PumpMode' AND state = 'Suspended'
            ORDER BY start_timestamp, id
            """,
            r => new Row(
                r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), (r.GetDateTime(3) - _t0).TotalMinutes,
                r.IsDBNull(4) ? null : (r.GetDateTime(4) - _t0).TotalMinutes),
            ("tenant", tenant.TenantId));
    }

    private async Task<(double, double?)[]> SuspensionsAsync(TenantContext tenant) =>
        [.. (await RowsAsync(tenant)).Select(r => (r.Start, r.End))];

    [Fact]
    public async Task A_suspend_and_the_resume_a_later_sync_brings_are_one_closed_suspension()
    {
        var tenant = await NewTenantAsync();

        await PublishAsync(tenant, Event("s", Suspend, 0));
        (await SuspensionsAsync(tenant)).Should().Equal((0, null));
        await PublishAsync(tenant, Event("r", Resume, 60));

        var row = (await RowsAsync(tenant)).Should().ContainSingle().Subject;
        (row.Start, row.End, row.Source, row.Key).Should().Be((0, 60, Source, PumpSuspensionSpanKeys.OfDeviceEvent("s")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_events_sent_again_write_nothing(bool syncKeyed)
    {
        var tenant = await NewTenantAsync();
        DeviceEvent[] Events() =>
        [
            Event("s0", Suspend, 0, syncKeyed: syncKeyed), Event("r60", Resume, 60, syncKeyed: syncKeyed),
            Event("s90", Suspend, 90, syncKeyed: syncKeyed),
        ];
        await PublishAsync(tenant, Events());
        var first = await RowsAsync(tenant);

        await PublishAsync(tenant, Events());
        await PublishAsync(tenant, Events()[0]);
        await PublishAsync(tenant, Events()[1..]);

        first.Select(r => (r.Start, r.End)).Should().Equal((0, 60), (90, null));
        (await RowsAsync(tenant)).Should().Equal(first);
        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM state_spans WHERE tenant_id = @tenant", ("tenant", tenant.TenantId))).Should().Be(2);
    }

    [Fact]
    public async Task What_a_person_wrote_on_an_open_suspension_stays_when_the_suspend_is_sent_again()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0));
        await EditAsync(tenant, span =>
        {
            span.StartTimestamp = At(-10);
            span.Metadata = new() { ["notes"] = "set change" };
        });

        await PublishAsync(tenant, Event("s", Suspend, 0));
        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));

        (await SuspensionsAsync(tenant)).Should().Equal((-10, 60));
        await InScopeAsync(tenant, async services =>
            (await services.GetRequiredService<IStateSpanRepository>().GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Single().Metadata.TryReadString("notes").Should().Be("set change"));
    }

    [Fact]
    public async Task A_suspend_whose_span_was_never_written_opens_it_when_it_is_sent_again()
    {
        var tenant = await NewTenantAsync();
        await InScopeAsync(tenant, services => services.GetRequiredService<Core.Contracts.V4.Repositories.IDeviceEventRepository>()
            .BulkCreateAsync([Event("s", Suspend, 0), Event("r", Resume, 60)], WriteOrigin.Live));
        (await SuspensionsAsync(tenant)).Should().BeEmpty();

        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));

        (await SuspensionsAsync(tenant)).Should().Equal((0, 60));
    }

    /// <summary>Moments apart the two suspends are copies of one, and further apart the second takes over from the first.</summary>
    [Theory]
    [InlineData(0.1, true)]
    [InlineData(0.1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task A_connector_and_a_treatment_of_one_pump_do_not_count_a_minute_twice(double apart, bool connectorFirst)
    {
        var tenant = await NewTenantAsync();
        Func<Task>[] writes =
        [
            () => PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60)),
            async () =>
            {
                await StoreTreatmentAsync(tenant, "Pump Suspend", apart);
                await StoreTreatmentAsync(tenant, "Pump Resume", 60);
            },
        ];
        foreach (var write in connectorFirst ? writes : writes.Reverse())
            await write();

        var spans = await SuspensionsAsync(tenant);
        spans.Zip(spans.Skip(1)).Should().OnlyContain(pair => pair.First.Item2 <= pair.Second.Item1);
        spans.Sum(s => s.Item2!.Value - s.Item1).Should().BeApproximately(60, apart < 1 ? apart + 0.001 : 0.001);
    }

    [Fact]
    public async Task Events_of_one_second_fold_in_the_order_the_pump_logged_them()
    {
        var resumed = await NewTenantAsync();
        await PublishAsync(resumed, Event("b", Suspend, 0), Event("a", Resume, 0));
        (await SuspensionsAsync(resumed)).Should().Equal((0, 0));

        var suspended = await NewTenantAsync();
        await PublishAsync(suspended, Event("b", Resume, 0), Event("a", Suspend, 0));
        (await SuspensionsAsync(suspended)).Should().Equal((0, null));
    }

    [Fact]
    public async Task Events_mirrored_with_their_own_spans_open_none()
    {
        var tenant = await NewTenantAsync();

        await PublishAsync(tenant, Event("s", Suspend, 0, DataSources.NocturneRemoteConnector));

        (await SuspensionsAsync(tenant)).Should().BeEmpty();
    }

    /// <summary>
    /// A corrected pump clock moves both events, and the store ends the repeated suspension where the next one now
    /// starts, whether the connector re-dates its rows or sends them again at their new times.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connector_that_moves_its_events_moves_their_suspensions(bool redate)
    {
        var tenant = await NewTenantAsync();
        DeviceEvent[] Events(double by) =>
            [Event("s0", Suspend, 0 + by), Event("s30", Suspend, 30 + by), Event("r60", Resume, 60 + by), Event("s90", Suspend, 90 + by)];
        await PublishAsync(tenant, Events(0));
        (await SuspensionsAsync(tenant)).Should().Equal((0, 30), (30, 60), (90, null));

        if (redate)
            await RedateAsync(tenant, Events(-120));
        await PublishAsync(tenant, Events(-120));

        (await SuspensionsAsync(tenant)).Should().Equal((-120, -90), (-90, -60), (-30, null));
    }

    /// <summary>
    /// A connector with no time zone set stores a suspension ahead, and the fold ends it at its own start, or where the
    /// resume arrived, when the resume was synced sooner after it happened. The correction gives it its real length.
    /// </summary>
    [Theory]
    [InlineData(600, 60, 75, 600, true)]
    [InlineData(600, 60, 75, 600, false)]
    [InlineData(60, 50, 110, 110, true)]
    [InlineData(60, 50, 110, 110, false)]
    public async Task A_suspension_stored_ahead_has_its_length_once_its_events_are_moved_back(
        int ahead, int suspendSynced, int resumeSynced, int foldedEnd, bool redateOnly)
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, ahead));
        await ArrivedAsync(tenant, "s", suspendSynced);
        await InScopeAsync(tenant, services => services.GetRequiredService<Core.Contracts.V4.Repositories.IDeviceEventRepository>()
            .BulkCreateAsync([Event("r", Resume, ahead + 70)], WriteOrigin.Live));
        await ArrivedAsync(tenant, "r", resumeSynced);
        await PublishAsync(tenant, Event("r", Resume, ahead + 70));
        (await SuspensionsAsync(tenant)).Should().Equal([(ahead, foldedEnd)], "the resume reads as ahead of the suspend");

        DeviceEvent[] corrected = [Event("s", Suspend, 0), Event("r", Resume, 70)];
        await (redateOnly ? RedateAsync(tenant, corrected) : PublishAsync(tenant, corrected));

        (await SuspensionsAsync(tenant)).Should().Equal((0, 70));
    }

    /// <summary>Sets when the server stored the event under <paramref name="id"/>, and the span it opened.</summary>
    private async Task ArrivedAsync(TenantContext tenant, string id, double minutes)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            UPDATE device_events SET sys_created_at = @at WHERE tenant_id = @tenant AND legacy_id = @id;
            UPDATE state_spans SET created_at = @at WHERE tenant_id = @tenant AND original_id = @key;
            """,
            ("at", At(minutes)), ("tenant", tenant.TenantId), ("id", id), ("key", PumpSuspensionSpanKeys.OfDeviceEvent(id)));
    }

    /// <summary>The spans move before the events, so a write of the events that fails leaves them to a second move.</summary>
    [Fact]
    public async Task Spans_moved_before_their_events_were_written_move_once()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));
        DeviceEvent[] moved = [Event("s", Suspend, 60), Event("r", Resume, 120)];

        await InScopeAsync(tenant, services =>
            services.GetRequiredService<ITreatmentService>().MovePumpSuspensionsAsync(moved, WriteOrigin.Backfill));
        await RedateAsync(tenant, moved);

        (await SuspensionsAsync(tenant)).Should().Equal((60, 120));
    }

    [Fact]
    public async Task A_suspension_the_next_one_ended_still_ends_where_that_one_starts_when_that_one_moves_further()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s0", Suspend, 0), Event("s30", Suspend, 30));

        await RedateAsync(tenant, Event("s0", Suspend, 120), Event("s30", Suspend, 165));

        (await SuspensionsAsync(tenant)).Should().Equal((120, 165), (165, null));
    }

    [Fact]
    public async Task A_suspend_that_moves_alone_to_its_resume_suspends_nothing()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 30));

        await RedateAsync(tenant, Event("s", Suspend, 30));

        (await SuspensionsAsync(tenant)).Should().Equal((30, 30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resume_that_moves_alone_moves_the_end(bool redate)
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));

        await (redate ? RedateAsync(tenant, Event("r", Resume, 45)) : PublishAsync(tenant, Event("r", Resume, 45)));

        (await SuspensionsAsync(tenant)).Should().Equal((0, 45));
    }

    [Fact]
    public async Task An_end_a_person_set_stays_when_the_events_do()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0));
        await EditAsync(tenant, span => span.EndTimestamp = At(45));

        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));
        (await SuspensionsAsync(tenant)).Should().Equal((0, 45));

        await RedateAsync(tenant, Event("s", Suspend, 5), Event("r", Resume, 65));
        (await SuspensionsAsync(tenant)).Should().Equal((5, 45));
    }

    /// <summary>
    /// An event keeps the time a person gave it when the connector sends the source's again, and the suspension it
    /// opened or ended stays with it.
    /// </summary>
    [Theory]
    [InlineData("s", true)]
    [InlineData("s", false)]
    [InlineData("r", true)]
    [InlineData("r", false)]
    public async Task A_suspension_stays_with_the_event_whose_time_a_person_set(string edited, bool redate)
    {
        var tenant = await NewTenantAsync();
        DeviceEvent[] Events() => [Event("s", Suspend, 0), Event("r", Resume, 60)];
        await PublishAsync(tenant, Events());
        await SetTimeByPersonAsync(tenant, edited, edited == "s" ? 10 : 70);
        (double, double?)[] expected = edited == "s" ? [(10, 60)] : [(0, 70)];
        (await SuspensionsAsync(tenant)).Should().Equal(expected);

        await (redate ? RedateAsync(tenant, Events()) : PublishAsync(tenant, Events()));

        (await SuspensionsAsync(tenant)).Should().Equal(expected);
    }

    /// <summary>Puts an event and its suspension at a time a person set.</summary>
    private async Task SetTimeByPersonAsync(TenantContext tenant, string id, double minutes)
    {
        await InScopeAsync(tenant, services => services.GetRequiredService<ITreatmentService>().MovePumpSuspensionsAsync(
            [Event(id, id == "s" ? Suspend : Resume, minutes)], WriteOrigin.Live));
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            UPDATE device_events SET "timestamp" = @at, edited_fields = 'Timestamp' WHERE tenant_id = @tenant AND legacy_id = @id;
            """,
            ("at", At(minutes)), ("tenant", tenant.TenantId), ("id", id));
    }

    [Fact]
    public async Task A_suspension_a_person_deleted_does_not_come_back()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0));
        var id = (await RowsAsync(tenant)).Single().Id;
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                "UPDATE state_spans SET deleted_at = now(), deleted_by_user = true WHERE id = @id", ("id", id));

        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));

        (await SuspensionsAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_rebuild_resets_and_folds_the_connectors_suspensions_too()
    {
        var tenant = await NewTenantAsync();
        await PublishAsync(tenant, Event("s", Suspend, 0), Event("r", Resume, 60));

        await InScopeAsync(tenant, async services =>
        {
            var treatments = services.GetRequiredService<ITreatmentService>();
            (await services.GetRequiredService<IStateSpanRepository>().ResetPumpModeSpansAsync(At(-1), WriteOrigin.Backfill)).Should().Be(1);
            (await SuspensionsAsync(tenant)).Should().BeEmpty();
            var inputs = await treatments.GetPumpSuspensionInputsAsync(At(-1), null, 10);
            (await treatments.ReplayPumpSuspensionsAsync([.. inputs.Select(i => i.Id)], WriteOrigin.Backfill))
                .Keys.Should().Equal(PumpSuspensionSpanKeys.OfDeviceEvent("s"));
        });

        (await SuspensionsAsync(tenant)).Should().Equal((0, 60));
    }
}
