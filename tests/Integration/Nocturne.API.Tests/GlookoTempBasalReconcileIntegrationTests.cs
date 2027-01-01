using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Glooko temp basals stored under one time zone history and synced under another, on Postgres: an ordinary
/// sync deletes no span outside the raw range it read, and still deletes one it read past and did not find.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class GlookoTempBasalReconcileIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.GlookoConnector;

    private static readonly DateTimeOffset Midnight = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    private static long X(int hour) => Midnight.AddHours(hour).ToUnixTimeSeconds();

    private Task SyncAsync(string zone, IEnumerable<int> hours) => SyncAsync(zone, [.. hours.Select(X)]);

    private async Task SyncAsync(string zone, long[] starts)
    {
        var spans = new GlookoTempBasalMapper(Source, OneZoneGlookoTime.In(zone), NullLogger.Instance).TransformV3ToTempBasals(new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                ScheduledBasal = [.. starts.Select(start => new GlookoV3BasalDataPoint { X = start, Y = 1, Duration = 3600 })],
            },
        }).Spans;
        spans.ForEach(span => span.DataSource = Source);

        await using var scope = Scope();
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync(spans, Source, WriteOrigin.Backfill, positionOf: GlookoTempBasalId.PositionOf))
            .Should().BeTrue();
    }

    private AsyncServiceScope Scope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:glooko-reconcile");

    private async Task<List<(string LegacyId, bool Deleted)>> StoredAsync()
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT legacy_id, deleted_at IS NOT NULL FROM temp_basals WHERE tenant_id = @tenant AND data_source = @source";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);
        var rows = new List<(string, bool)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetBoolean(1)));
        return rows;
    }

    [Theory]
    [InlineData("America/New_York", "Europe/London", 10, 19)]
    [InlineData("Europe/London", "America/New_York", 5, 14)]
    public async Task An_ordinary_sync_after_a_history_edit_deletes_only_the_span_missing_in_the_raw_range_it_read(
        string before, string after, int first, int last)
    {
        await SyncAsync(before, Enumerable.Range(0, 20));

        await SyncAsync(after, Enumerable.Range(first, last - first + 1).Where(hour => hour != 12));

        var stored = await StoredAsync();
        stored.Should().HaveCount(20);
        stored.Where(row => row.Deleted).Select(row => row.LegacyId).Should().Equal(GlookoTempBasalId.V3Scheduled.Of(X(12)));
    }

    [Fact]
    public async Task On_V3_both_basals_of_a_repeated_hour_stay_and_the_one_Glooko_removes_goes()
    {
        var midnight = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        long[] night = [midnight, midnight + 3600, midnight + 3600, midnight + 7200];
        const string zone = "America/New_York";

        await SyncAsync(zone, night);
        await SyncAsync(zone, night);

        (await StoredAsync()).Should().HaveCount(4).And.OnlyContain(row => !row.Deleted);

        await SyncAsync(zone, [midnight, midnight + 3600, midnight + 7200]);

        (await StoredAsync()).Where(row => row.Deleted).Select(row => row.LegacyId)
            .Should().Equal(GlookoTempBasalId.V3Scheduled.Of(midnight + 3600, again: true));
    }

    /// <summary>In New York the clocks show 01:00 to 02:00 twice on 1 November 2026.</summary>
    [Fact]
    public async Task Both_hours_of_a_repeated_hour_are_stored_and_a_deleted_suspension_goes_and_can_come_back()
    {
        const string repeated = "2026-11-01T01:00:00.000Z";
        const string noon = "2026-11-01T12:00:00.000Z";
        var time = OneZoneGlookoTime.In("America/New_York");
        var basals = new GlookoTempBasalMapper(Source, time, NullLogger.Instance);
        var modes = new GlookoStateSpanMapper(Source, time, NullLogger.Instance);
        GlookoBatchData Batch(bool suspendDeleted) => new()
        {
            ScheduledBasals =
            [
                new GlookoBasal { Timestamp = repeated, Rate = 0.5, Duration = 3600 },
                new GlookoBasal { Timestamp = repeated, Rate = 0.9, Duration = 3600 },
            ],
            SuspendBasals = [new GlookoSuspendBasal { Timestamp = noon, Duration = 600, SoftDeleted = suspendDeleted }],
        };

        await using var scope = Scope();
        var publisher = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        await PublishAsync(Batch(suspendDeleted: false));
        var gone = Batch(suspendDeleted: true);
        var modeId = modes.DeletedV2StateSpans(gone);

        (await StoredAsync()).Should().HaveCount(3).And.OnlyContain(row => !row.Deleted);
        (await publisher.Metadata.GetStateSpansKeyedAsync(modeId)).Should().ContainSingle();

        (await publisher.Treatments.DeleteTempBasalsAsync("another-connector", basals.TransformV2ToTempBasals(gone).DeletedIds)).Should().Be(0);
        (await publisher.Treatments.DeleteTempBasalsAsync(Source, basals.TransformV2ToTempBasals(gone).DeletedIds)).Should().Be(1);
        (await publisher.Metadata.WithdrawStateSpansAsync("another-connector", StateSpanCategory.PumpMode, modeId)).Should().Be(0);
        (await publisher.Metadata.WithdrawStateSpansAsync(Source, StateSpanCategory.PumpMode, modeId)).Should().Be(1);

        (await StoredAsync()).Where(row => row.Deleted).Should().ContainSingle();
        (await publisher.Metadata.GetStateSpansKeyedAsync(modeId)).Should().BeEmpty();

        await PublishAsync(Batch(suspendDeleted: false));

        (await StoredAsync()).Where(row => !row.Deleted).Should().HaveCount(3);
        (await publisher.Metadata.GetStateSpansKeyedAsync(modeId)).Should().ContainSingle();

        async Task PublishAsync(GlookoBatchData batch)
        {
            var spans = basals.TransformV2ToTempBasals(batch).Spans;
            spans.ForEach(span => span.DataSource = Source);
            (await publisher.Treatments.PublishTempBasalsAsync(
                spans, Source, WriteOrigin.Backfill, reconcile: false, positionOf: GlookoTempBasalId.PositionOf)).Should().BeTrue();
            (await publisher.Metadata.PublishStateSpansAsync(
                modes.TransformV2ToStateSpans(batch), Source, WriteOrigin.Backfill)).Should().BeTrue();
        }
    }
}
