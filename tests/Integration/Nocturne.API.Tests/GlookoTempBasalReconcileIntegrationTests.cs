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

    private async Task SyncAsync(string zone, IEnumerable<int> hours)
    {
        var spans = new GlookoTempBasalMapper(Source, OneZoneGlookoTime.In(zone), NullLogger.Instance).TransformV3ToTempBasals(new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                ScheduledBasal = [.. hours.Select(hour => new GlookoV3BasalDataPoint { X = X(hour), Y = 1, Duration = 3600 })],
            },
        }).Spans;
        spans.ForEach(span => span.DataSource = Source);

        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:glooko-reconcile");
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync(spans, Source, WriteOrigin.Backfill, positionOf: GlookoTempBasalId.PositionOf))
            .Should().BeTrue();
    }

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
}
