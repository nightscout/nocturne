using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The records a re-correction moves in place: each type keyed only by its legacy id, which a plain
/// re-publish would skip, is moved by the re-date and left alone by a second one.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ConnectorRedateStoredRowsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "redate-stored-rows";

    private static readonly DateTime Stored = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Move = TimeSpan.FromHours(-5);

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:redate-stored-rows");

    private sealed record Row(Guid Id, DateTime At, bool Deleted, DateTime UpdatedAt);

    private async Task<Row> RowAsync(string table, string legacyId)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, \"timestamp\", deleted_at IS NOT NULL, sys_updated_at FROM {table} " +
            "WHERE tenant_id = @tenant AND data_source = @source AND legacy_id = @legacy";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);
        command.Parameters.AddWithValue("legacy", legacyId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"{table} holds {legacyId}");
        return new Row(reader.GetGuid(0), reader.GetDateTime(1), reader.GetBoolean(2), reader.GetDateTime(3));
    }

    private async Task AssertMovedOnceAsync<T>(
        string table,
        Func<string, DateTime, T> make,
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> publish,
        Func<IConnectorPublisher, IEnumerable<T>, Task<bool>> redate)
    {
        var legacyId = $"{table}-{Guid.NewGuid():N}";

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            (await publish(publisher, [make(legacyId, Stored)])).Should().BeTrue();
        }

        var before = await RowAsync(table, legacyId);
        before.At.Should().Be(Stored);

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            (await publish(publisher, [make(legacyId, Stored + Move)])).Should().BeTrue();
        }

        (await RowAsync(table, legacyId)).At.Should().Be(Stored, "a publish alone skips a row held under its legacy id");

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            (await redate(publisher, [make(legacyId, Stored + Move)])).Should().BeTrue();
        }

        var moved = await RowAsync(table, legacyId);
        moved.Id.Should().Be(before.Id);
        moved.Deleted.Should().BeFalse();
        moved.At.Should().Be(Stored + Move);

        await using (var scope = OpenScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
            (await redate(publisher, [make(legacyId, Stored + Move)])).Should().BeTrue();
        }

        (await RowAsync(table, legacyId)).Should().BeEquivalentTo(moved);
    }

    [Fact]
    public Task A_basal_injection_keyed_only_by_its_legacy_id_is_moved_once() => AssertMovedOnceAsync(
        "basal_injections",
        (id, at) => new BasalInjection { LegacyId = id, Timestamp = at, Units = 10, DataSource = Source },
        (p, r) => p.Treatments.PublishBasalInjectionsAsync(r, Source, WriteOrigin.Backfill),
        (p, r) => p.Treatments.RedateBasalInjectionsAsync(r, Source));

    [Fact]
    public Task A_bg_check_keyed_only_by_its_legacy_id_is_moved_once() => AssertMovedOnceAsync(
        "bg_checks",
        (id, at) => new BGCheck { LegacyId = id, Timestamp = at, Glucose = 120, DataSource = Source },
        (p, r) => p.Treatments.PublishBGChecksAsync(r, Source, WriteOrigin.Backfill),
        (p, r) => p.Treatments.RedateBGChecksAsync(r, Source));

    [Fact]
    public Task A_carb_intake_keyed_only_by_its_legacy_id_is_moved_once() => AssertMovedOnceAsync(
        "carb_intakes",
        (id, at) => new CarbIntake { LegacyId = id, Timestamp = at, Carbs = 30, DataSource = Source },
        (p, r) => p.Treatments.PublishCarbIntakesAsync(r, Source, WriteOrigin.Backfill),
        (p, r) => p.Treatments.RedateCarbIntakesAsync(r, Source));

    [Fact]
    public Task A_bolus_keyed_only_by_its_legacy_id_is_moved_once() => AssertMovedOnceAsync(
        "boluses",
        (id, at) => new Bolus { LegacyId = id, Timestamp = at, Insulin = 2, DataSource = Source },
        (p, r) => p.Treatments.PublishBolusesAsync(r, Source, WriteOrigin.Backfill),
        (p, r) => p.Treatments.RedateBolusesAsync(r, Source));

    [Fact]
    public Task A_device_event_keyed_only_by_its_legacy_id_is_moved_once() => AssertMovedOnceAsync(
        "device_events",
        (id, at) => new DeviceEvent { LegacyId = id, Timestamp = at, EventType = DeviceEventType.SiteChange, DataSource = Source },
        (p, r) => p.Device.PublishDeviceEventsAsync(r, Source, WriteOrigin.Backfill),
        (p, r) => p.Device.RedateDeviceEventsAsync(r, Source));
}
