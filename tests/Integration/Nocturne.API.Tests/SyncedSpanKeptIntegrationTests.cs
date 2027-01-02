using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A Nightscout pull or a connector sends again, changes or takes back the record of a span that a person moved to another
/// category. The span stays as the person left it, and the owner is told nothing of it, since a sync repeats.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class SyncedSpanKeptIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Pull = DataSources.NightscoutConnector;
    private const string Connector = DataSources.NocturneRemoteConnector;

    private readonly DateTimeOffset _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-30).ToUnixTimeMilliseconds() / 60_000 * 60_000);
    private readonly string _id = Guid.NewGuid().ToString("N")[..24];

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private async Task<T> SyncAsync<T>(Func<IConnectorPublisher, Task<T>> sync)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false), "test:sync");
        return await sync(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    private async Task<StateSpanEntity?> SpanAsync(Guid id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Set<StateSpanEntity>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == id);
    }

    private async Task<Guid> TheSpanAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Set<StateSpanEntity>().Select(s => s.Id).SingleAsync();
    }

    /// <summary>A person who signed in moves the one span stored to <paramref name="category"/>.</summary>
    private async Task<StateSpanEntity> MoveAsync(Guid id, StateSpanCategory category)
    {
        await using var connection = await OpenPostgresAsync();
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(connection, Fixture.TenantId, "Mover");
        using var person = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));
        var metadata = JsonSerializer.Deserialize<JsonElement>((await SpanAsync(id))!.MetadataJson ?? "{}");
        var answer = await person.PutAsJsonAsync(
            $"/api/v4/state-spans/{id}",
            new { category = category.ToString(), state = "Moved", endMills = _at.AddHours(1).ToUnixTimeMilliseconds(), metadata });
        answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
        return (await SpanAsync(id))!;
    }

    private async Task AssertNobodyIsToldAsync()
    {
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/rejected-uploads")).GetProperty("data").GetArrayLength().Should().Be(0);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.InAppNotifications.IgnoreQueryFilters().CountAsync(n => n.TenantId == Fixture.TenantId && n.Type == "data.rejected_uploads"))
            .Should().Be(0);
    }

    private DeviceStatus Status(int minutes, double reservoir, bool suspended = false)
    {
        var at = Iso(_at.AddMinutes(minutes));
        var status = new JsonObject
        {
            ["_id"] = _id,
            ["device"] = "it-loop",
            ["created_at"] = at,
            ["mills"] = _at.AddMinutes(minutes).ToUnixTimeMilliseconds(),
            ["pump"] = new JsonObject { ["clock"] = at, ["reservoir"] = reservoir, ["suspended"] = suspended },
            ["loop"] = new JsonObject { ["name"] = "Loop", ["timestamp"] = at },
        };
        if (!suspended)
            status["override"] = new JsonObject { ["active"] = true, ["name"] = "Run", ["multiplier"] = 0.6, ["timestamp"] = at };
        return status.Deserialize<DeviceStatus>()!;
    }

    public static IEnumerable<object[]> StatusSyncs =>
        from source in new[] { Pull, Connector }
        from suspended in new[] { false, true }
        from movedTo in new[] { StateSpanCategory.DataExclusion, suspended ? StateSpanCategory.PumpConnectivity : StateSpanCategory.Exercise }
        from how in new[] { "live", "history fill", "recent" }
        select new object[] { source, suspended, movedTo, how };

    [Theory]
    [MemberData(nameof(StatusSyncs))]
    public async Task The_moved_span_of_a_status_stays_when_a_sync_gives_it_other_times(
        string source, bool suspended, StateSpanCategory movedTo, string how)
    {
        await SendAsync(0, 100);
        var moved = await MoveAsync(await TheSpanAsync(), movedTo);

        await SendAsync(-10, 90);
        await SendAsync(-10, 90);
        await SendAsync(-20, 80);

        (await SpanAsync(moved.Id)).Should().BeEquivalentTo(moved);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.PumpSnapshots.Select(p => p.Reservoir).SingleAsync()).Should().Be(80, "the rest of the status is stored");
        await AssertNobodyIsToldAsync();

        Task SendAsync(int minutes, double reservoir) => SyncAsync<object?>(async p => how == "recent" && reservoir < 100
            ? await p.Device.PublishRecentDeviceStatusAsync([Status(minutes, reservoir, suspended)], source, WriteOrigin.Live)
            : await p.Device.PublishDeviceStatusAsync(
                [Status(minutes, reservoir, suspended)], source, how == "history fill" ? WriteOrigin.Backfill : WriteOrigin.Live));
    }

    [Theory]
    [InlineData(Pull)]
    [InlineData(Connector)]
    public async Task An_override_moved_back_follows_its_status_again(string source)
    {
        await SyncAsync(p => p.Device.PublishDeviceStatusAsync([Status(0, 100)], source, WriteOrigin.Live));
        var id = await TheSpanAsync();
        await MoveAsync(id, StateSpanCategory.DataExclusion);
        await MoveAsync(id, StateSpanCategory.Override);

        await SyncAsync(p => p.Device.PublishDeviceStatusAsync([Status(-10, 90)], source, WriteOrigin.Live));

        (await SpanAsync(id))!.StartTimestamp.Should().Be(_at.AddMinutes(-10).UtcDateTime);

        (await SyncAsync(p => p.Device.DeleteDeviceStatusesAsync(source, new HashSet<string> { _id }))).Should().Be(1);
        (await SpanAsync(id)).Should().BeNull();
    }

    private StateSpan Span(StateSpanCategory category, int minutes, bool ofAStatus = false) => new()
    {
        Category = category,
        State = category == StateSpanCategory.PumpMode ? "Suspended" : "Custom",
        StartTimestamp = _at.UtcDateTime,
        EndTimestamp = _at.AddMinutes(minutes).UtcDateTime,
        OriginalId = _id,
        Metadata = ofAStatus
            ? new() { [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection }
            : new() { ["label"] = "it" },
    };

    private Task PublishSpanAsync(StateSpan span) =>
        SyncAsync(p => p.Metadata.PublishStateSpansAsync([span], Connector, WriteOrigin.Live));

    /// <summary>A connector that stores its time spans itself. The start and the end of another kind still follow it.</summary>
    [Theory]
    [InlineData(StateSpanCategory.PumpMode, false, StateSpanCategory.DataExclusion, true)]
    [InlineData(StateSpanCategory.PumpMode, false, StateSpanCategory.PumpConnectivity, true)]
    [InlineData(StateSpanCategory.Override, true, StateSpanCategory.DataExclusion, true)]
    [InlineData(StateSpanCategory.Override, true, StateSpanCategory.Exercise, true)]
    [InlineData(StateSpanCategory.Exercise, false, StateSpanCategory.DataExclusion, false)]
    public async Task A_moved_span_that_its_connector_changes(
        StateSpanCategory category, bool ofAStatus, StateSpanCategory movedTo, bool staysWhole)
    {
        await PublishSpanAsync(Span(category, 30, ofAStatus));
        var moved = await MoveAsync(await TheSpanAsync(), movedTo);
        moved.EndTimestamp.Should().Be(_at.AddHours(1).UtcDateTime);

        var later = Span(category, 50, ofAStatus);
        later.StartTimestamp = _at.AddMinutes(-15).UtcDateTime;
        await PublishSpanAsync(later);

        var stored = (await SpanAsync(moved.Id))!;
        stored.Category.Should().Be(movedTo.ToString());
        if (staysWhole)
            stored.Should().BeEquivalentTo(moved);
        else
            stored.StartTimestamp.Should().Be(later.StartTimestamp);
        await AssertNobodyIsToldAsync();
    }

    /// <summary>A Nocturne copied from can hold the move itself. Nobody moved the span here, so it follows as before.</summary>
    [Fact]
    public async Task A_span_moved_where_it_was_copied_from_still_gets_its_times()
    {
        await PublishSpanAsync(Span(StateSpanCategory.DataExclusion, 30));
        var id = await TheSpanAsync();

        await PublishSpanAsync(Span(StateSpanCategory.PumpMode, 50));

        (await SpanAsync(id))!.EndTimestamp.Should().Be(_at.AddMinutes(50).UtcDateTime);
    }

    public enum Road { Spans, CopiedRows, Treatments, TreatmentTakenBack, TreatmentRetyped, Activities, DeviceStatuses }

    private Task StoreAsync(Road road) => road switch
    {
        Road.Spans or Road.CopiedRows => PublishSpanAsync(Span(StateSpanCategory.PumpMode, 30)),
        Road.Activities => SyncAsync(p => p.Metadata.PublishActivityAsync(
            [new Activity { Id = _id, Type = "running", Mills = _at.ToUnixTimeMilliseconds(), Duration = 30 }], Pull, WriteOrigin.Live)),
        Road.DeviceStatuses => SyncAsync(p => p.Device.PublishDeviceStatusAsync([Status(0, 100)], Pull, WriteOrigin.Live)),
        _ => SyncAsync(p => p.Treatments.PublishTreatmentsAsync([Treatment("Temporary Override")], Pull, WriteOrigin.Live)),
    };

    private Treatment Treatment(string eventType) => new()
    {
        Id = _id,
        EventType = eventType,
        CreatedAt = Iso(_at),
        Mills = _at.ToUnixTimeMilliseconds(),
        Duration = eventType == "Note" ? null : 30,
        Reason = "Run",
        DataSource = Pull,
        Notes = eventType == "Note" ? "rested" : null,
    };

    private async Task TakeBackAsync(Road road)
    {
        HashSet<string> ids = [_id];
        var invalid = Treatment("Temporary Override");
        invalid.IsValid = false;
        await (road switch
        {
            Road.Spans => (Task)SyncAsync(p => p.Metadata.WithdrawStateSpansAsync(Connector, StateSpanCategory.PumpMode, ids)),
            Road.CopiedRows => SyncAsync(p => p.Copied.DeleteRowsAsync(CopiedRowKind.StateSpan, Connector, [_id])),
            Road.Treatments => SyncAsync(p => p.Treatments.DeleteTreatmentsAsync(Pull, ids)),
            Road.TreatmentTakenBack => SyncAsync(p => p.Treatments.PublishTreatmentsAsync([invalid], Pull, WriteOrigin.Live)),
            Road.TreatmentRetyped => SyncAsync(p => p.Treatments.PublishTreatmentsAsync([Treatment("Note")], Pull, WriteOrigin.Live)),
            Road.Activities => SyncAsync(p => p.Metadata.DeleteActivityAsync(Pull, ids)),
            _ => SyncAsync(p => p.Device.DeleteDeviceStatusesAsync(Pull, ids)),
        });
    }

    public static IEnumerable<object[]> Roads =>
        from road in Enum.GetValues<Road>()
        from movedTo in new[]
        {
            StateSpanCategory.DataExclusion,
            road switch
            {
                Road.Spans or Road.CopiedRows => StateSpanCategory.PumpConnectivity,
                Road.Activities => StateSpanCategory.Illness,
                _ => StateSpanCategory.Exercise,
            },
        }
        select new object[] { road, movedTo };

    [Theory]
    [MemberData(nameof(Roads))]
    public async Task A_moved_span_stays_when_its_source_takes_the_record_back(Road road, StateSpanCategory movedTo)
    {
        await StoreAsync(road);
        var moved = await MoveAsync(await TheSpanAsync(), movedTo);

        await TakeBackAsync(road);
        await TakeBackAsync(road);

        (await SpanAsync(moved.Id)).Should().BeEquivalentTo(moved);
        await AssertNobodyIsToldAsync();
    }

    /// <summary>
    /// The catch-up of a pull reads the same documents at each sync, and asks the source for what it no longer serves. So
    /// many missing end the deletes of the others.
    /// </summary>
    [Theory]
    [InlineData(Road.Treatments, StateSpanCategory.Override, StateSpanCategory.Exercise)]
    [InlineData(Road.TreatmentTakenBack, StateSpanCategory.Override, StateSpanCategory.Exercise)]
    [InlineData(Road.TreatmentRetyped, StateSpanCategory.Override, StateSpanCategory.Exercise)]
    [InlineData(Road.Activities, StateSpanCategory.Exercise, StateSpanCategory.Illness)]
    public async Task A_moved_span_is_no_work_for_the_next_sync_until_it_is_moved_back(
        Road road, StateSpanCategory reported, StateSpanCategory movedTo)
    {
        await StoreAsync(road);
        var id = await TheSpanAsync();
        (await MissingAsync()).Should().BeTrue();
        await MoveAsync(id, movedTo);

        await CatchUpAsync();
        (await CatchUpAsync()).Should().Be(0);
        (await MissingAsync()).Should().Be(road == Road.TreatmentRetyped, "the note is still stored");

        await MoveAsync(id, reported);
        (await MissingAsync()).Should().BeTrue();
        if (road is Road.TreatmentTakenBack or Road.TreatmentRetyped)
        {
            (await CatchUpAsync()).Should().Be(1);
            (await SpanAsync(id)).Should().BeNull();
        }

        async Task<bool> MissingAsync() => (road == Road.Activities
                ? await SyncAsync(p => p.Metadata.GetStoredActivityIdsAsync(Pull, _at.UtcDateTime.AddHours(-1), _at.UtcDateTime.AddHours(1)))
                : await SyncAsync(p => p.Treatments.GetStoredTreatmentIdsAsync(Pull, _at.UtcDateTime.AddHours(-1), _at.UtcDateTime.AddHours(1))))
            .ContainsKey(_id);

        Task<int?> CatchUpAsync()
        {
            var treatment = Treatment(road == Road.TreatmentRetyped ? "Note" : "Temporary Override");
            treatment.IsValid = road == Road.TreatmentTakenBack ? false : null;
            return road is Road.TreatmentTakenBack or Road.TreatmentRetyped
                ? SyncAsync(p => p.Treatments.PublishRecentTreatmentsAsync([treatment], Pull, WriteOrigin.Live))
                : Task.FromResult<int?>(0);
        }
    }

    /// <summary>A copied row that a person changed in any way stays, also when they took the change back.</summary>
    [Theory]
    [InlineData(Road.Spans, StateSpanCategory.PumpMode)]
    [InlineData(Road.Treatments, StateSpanCategory.Override)]
    [InlineData(Road.TreatmentTakenBack, StateSpanCategory.Override)]
    [InlineData(Road.TreatmentRetyped, StateSpanCategory.Override)]
    [InlineData(Road.Activities, StateSpanCategory.Exercise)]
    [InlineData(Road.DeviceStatuses, StateSpanCategory.Override)]
    public async Task A_span_that_nobody_moved_or_that_was_moved_back_goes_with_its_record(Road road, StateSpanCategory reported)
    {
        foreach (var movedBack in new[] { false, true })
        {
            await StoreAsync(road);
            var id = await TheSpanAsync();
            if (movedBack)
            {
                await MoveAsync(id, StateSpanCategory.DataExclusion);
                await MoveAsync(id, StateSpanCategory.Illness);
                await MoveAsync(id, reported);
            }

            await TakeBackAsync(road);

            (await SpanAsync(id)).Should().BeNull($"moved back: {movedBack}");
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            await db.Set<StateSpanEntity>().IgnoreQueryFilters().Where(s => s.Id == id).ExecuteDeleteAsync();
        }
    }
}
