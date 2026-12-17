using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Temp basals published the way a connector without its own publish order does, through the route a
/// run dispatches: a re-correction moves and inserts spans and deletes none, in either direction of a zone
/// change and across the chunks of one run, and an ordinary run still reconciles.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ConnectorRecorrectionReconcileIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "probe-reconcile";

    [ConnectorRegistration("Probe", "probe-reconcile", "PROBE", "Probe", Manufacturer = null, Relay = false)]
    private sealed class ProbeConfig : BaseConnectorConfiguration;

    private sealed class ProbeConnector(IConnectorPublisher publisher, Func<ProbeConnector, SyncResult, Task> body)
        : BaseConnectorService<ProbeConfig>(
            new HttpClient(),
            new ConnectorServerResolver<ProbeConfig>(null, null, null),
            NullLogger<ProbeConnector>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            TimeProvider.System,
            publisher)
    {
        protected override string ConnectorSource => Source;
        public override string ServiceName => "Probe";

        public Task<bool> PublishAsync(SyncResult result, IEnumerable<TempBasal> spans) =>
            PublishRecordTypeAsync(result, [SyncDataType.TempBasals], spans.ToList(), new ProbeConfig(), CancellationToken.None);

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, ProbeConfig config, CancellationToken cancellationToken)
        {
            var result = new SyncResult { Success = true };
            await body(this, result);
            return result;
        }
    }

    private static readonly DateTime Midnight = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:recorrection-reconcile");

    private static TempBasal Span(int raw, int offset) => new()
    {
        LegacyId = $"rc_{raw}",
        StartTimestamp = Midnight.AddHours(raw - offset),
        EndTimestamp = Midnight.AddHours(raw - offset + 1),
        Rate = 1,
        Origin = TempBasalOrigin.Manual,
        DataSource = Source,
    };

    private static IEnumerable<TempBasal> Spans(int from, int count, int offset) =>
        Enumerable.Range(from, count).Select(raw => Span(raw, offset));

    private async Task RunAsync(SyncRequest request, params IEnumerable<TempBasal>[] chunks)
    {
        await using var scope = OpenScope();
        var connector = new ProbeConnector(
            scope.ServiceProvider.GetRequiredService<IConnectorPublisher>(),
            async (self, result) =>
            {
                foreach (var chunk in chunks)
                    (await self.PublishAsync(result, chunk)).Should().BeTrue();
            });
        (await connector.SyncDataAsync(request, new ProbeConfig(), CancellationToken.None)).Success.Should().BeTrue();
    }

    private static readonly SyncRequest Recorrection = SyncRequest.Recorrection(Midnight, Midnight.AddDays(1));

    private static readonly SyncRequest Ordinary = new() { From = Midnight, To = Midnight.AddDays(1), DataTypes = [SyncDataType.TempBasals] };

    private async Task StoreAsync(int offset, int count)
    {
        await using var scope = OpenScope();
        (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishTempBasalsAsync(Spans(0, count, offset), Source, Nocturne.Core.Contracts.V4.WriteOrigin.Backfill))
            .Should().BeTrue();
    }

    private sealed record Stored(string LegacyId, DateTime Start, bool Deleted);

    private async Task<List<Stored>> StoredAsync()
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT legacy_id, start_timestamp, deleted_at IS NOT NULL FROM temp_basals " +
            "WHERE tenant_id = @tenant AND data_source = @source ORDER BY start_timestamp";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);
        var rows = new List<Stored>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new Stored(reader.GetString(0), reader.GetDateTime(1), reader.GetBoolean(2)));
        return rows;
    }

    [Fact]
    public async Task A_recorrection_deletes_no_span_stored_before_the_fetch_when_the_zone_moves_earlier()
    {
        await StoreAsync(offset: -5, count: 20);

        await RunAsync(Recorrection, Spans(10, 10, 0));

        var stored = await StoredAsync();
        stored.Should().HaveCount(20);
        stored.Should().OnlyContain(row => !row.Deleted);
        stored.Single(row => row.LegacyId == "rc_12").Start.Should().Be(Midnight.AddHours(12));
        stored.Single(row => row.LegacyId == "rc_3").Start.Should().Be(Midnight.AddHours(8));
    }

    [Fact]
    public async Task A_recorrection_deletes_no_span_of_the_next_chunk_when_the_zone_moves_later()
    {
        await StoreAsync(offset: 0, count: 20);

        await RunAsync(Recorrection, Spans(0, 10, -5), Spans(10, 10, -5));

        var stored = await StoredAsync();
        stored.Should().HaveCount(20);
        stored.Should().OnlyContain(row => !row.Deleted);
        stored.Select(row => row.Start).Should().BeEquivalentTo(Spans(0, 20, -5).Select(span => span.StartTimestamp));
    }

    [Fact]
    public async Task A_recorrection_that_ends_after_its_first_chunk_leaves_the_next_chunks_spans_alone()
    {
        await StoreAsync(offset: 0, count: 20);

        await RunAsync(Recorrection, Spans(0, 10, -5));

        (await StoredAsync()).Should().OnlyContain(row => !row.Deleted);
    }

    [Fact]
    public async Task An_ordinary_run_still_reconciles_the_window_of_its_batch()
    {
        await StoreAsync(offset: -5, count: 20);

        await RunAsync(Ordinary, Spans(10, 10, 0));

        (await StoredAsync()).Where(row => row.Deleted).Should().NotBeEmpty();
    }
}
