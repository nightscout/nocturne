using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Mappers;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The state spans a connector or the v4 API writes by legacy id, against the keys Postgres holds: in a
/// case other than the one sent, with a start below the millisecond, or under another source. An edit that
/// would leave such a span ending before it starts is refused.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class StateSpanLegacyKeyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime Start = new(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddHours(1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_keyed_read_finds_a_span_whose_uuid_key_is_held_in_the_other_case(bool storedUpper)
    {
        var key = Guid.CreateVersion7().ToString();
        await InsertAsync(storedUpper ? key.ToUpperInvariant() : key, DataSources.TConnectSyncConnector, Start);

        var read = await KeyedAsync(storedUpper ? key : key.ToUpperInvariant());

        read.Should().ContainSingle().Which.StartTimestamp.Should().Be(Start);
    }

    [Fact]
    public async Task A_span_published_with_a_start_below_the_millisecond_is_read_back_at_the_millisecond()
    {
        var key = $"tandem_usermode_{Guid.CreateVersion7():N}";
        var start = Start.AddTicks(4321);
        await PublishAsync(DataSources.TConnectSyncConnector, Span(key, start));

        var read = await KeyedAsync(key);

        read.Should().ContainSingle().Which.StartTimestamp.Should().Be(RecordTime.AtMillisecond(start));
    }

    [Fact]
    public async Task A_v4_create_by_a_key_another_source_holds_is_refused_and_writes_nothing()
    {
        var key = $"glooko_exercise_{Guid.CreateVersion7():N}";
        await InsertAsync(key, DataSources.GlookoConnector, Start);

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/state-spans", new
        {
            category = nameof(StateSpanCategory.Exercise),
            state = "Exercise (Timed)",
            startMills = new DateTimeOffset(Start.AddMinutes(5)).ToUnixTimeMilliseconds(),
            originalId = key,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        var held = (await KeyedAsync(key)).Should().ContainSingle().Subject;
        (held.Source, held.State, held.StartTimestamp).Should().Be((DataSources.GlookoConnector, "Exercise", Start));
    }

    [Fact]
    public async Task A_v4_update_of_the_start_alone_past_the_stored_end_is_refused_with_both_times_and_writes_nothing()
    {
        var key = $"glooko_exercise_{Guid.CreateVersion7():N}";
        await InsertAsync(key, DataSources.GlookoConnector, Start);

        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{key}", new
        {
            state = "Walking",
            startMills = new DateTimeOffset(End.AddHours(1)).ToUnixTimeMilliseconds(),
        });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("state_span_ends_before_start");
        problem.RootElement.GetProperty("detail").GetString().Should()
            .Contain("2026-06-10T11:00:00").And.Contain("2026-06-10T12:00:00");
        var held = (await KeyedAsync(key)).Should().ContainSingle().Subject;
        (held.State, held.StartTimestamp, held.EndTimestamp).Should().Be(("Exercise", Start, (DateTime?)End));
    }

    [Fact]
    public async Task A_v4_create_of_a_data_exclusion_with_no_end_is_refused_and_writes_nothing()
    {
        var key = $"exclusion_{Guid.CreateVersion7():N}";

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/state-spans", new
        {
            category = nameof(StateSpanCategory.DataExclusion),
            state = nameof(DataExclusionState.SensorError),
            startMills = new DateTimeOffset(Start).ToUnixTimeMilliseconds(),
            originalId = key,
        });

        await ShouldBeRefusedWithoutEndAsync(response);
        (await LiveRowsAsync(key)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_v4_update_of_the_category_alone_that_makes_an_open_span_a_data_exclusion_is_refused_and_writes_nothing()
    {
        var key = $"exclusion_{Guid.CreateVersion7():N}";
        var open = Span(key, Start.AddDays(-Random.Shared.Next(30, 300)));
        open.EndTimestamp = null;
        await PublishAsync(DataSources.TConnectSyncConnector, open);

        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{key}", new
        {
            category = nameof(StateSpanCategory.DataExclusion),
        });

        await ShouldBeRefusedWithoutEndAsync(response);
        (await KeyedAsync(key)).Should().ContainSingle("it is still an exercise").Which.EndTimestamp.Should().BeNull();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{key}")).EnsureSuccessStatusCode();
    }

    private static async Task ShouldBeRefusedWithoutEndAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("state_span_data_exclusion_without_end");
    }

    [Fact]
    public async Task A_local_connectors_span_and_its_mirrored_copy_are_two_rows_grouped_as_duplicates()
    {
        var key = $"tandem_usermode_{Guid.CreateVersion7():N}";
        var start = Start.AddDays(-Random.Shared.Next(30, 300));
        await PublishAsync(DataSources.TConnectSyncConnector, Span(key, start));
        var mirrored = Span(key, start);
        mirrored.Id = Guid.CreateVersion7().ToString();
        mirrored.Source = DataSources.TConnectSyncConnector;
        await PublishAsync(DataSources.NocturneRemoteConnector, ImportHelper.PrepareStateSpansForImport([mirrored]).Single());

        var rows = await LiveRowsAsync(key, $"nocturneremote_{key}");

        rows.Select(row => (row.Source, row.Key)).Should().BeEquivalentTo(new[]
        {
            (DataSources.TConnectSyncConnector, key),
            (DataSources.NocturneRemoteConnector, $"nocturneremote_{key}"),
        });
        rows.Select(row => row.Group).Distinct().Should().ContainSingle().Which.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_remote_exercise_mirrored_by_both_crawls_is_one_row_beside_which_the_local_connector_writes(
        bool remoteHasOriginalId)
    {
        var key = $"tandem_usermode_{Guid.CreateVersion7():N}";
        var start = Start.AddDays(-Random.Shared.Next(30, 300));
        var remote = Span(remoteHasOriginalId ? key : null, start);
        remote.Id = Guid.CreateVersion7().ToString();
        remote.Source = DataSources.TConnectSyncConnector;
        var asActivity = ActivityStateSpanMapper.ToActivity(remote)!;
        var mirroredKey = $"nocturneremote_{remote.OriginalId ?? remote.Id}";

        await PublishAsync(DataSources.NocturneRemoteConnector, ImportHelper.PrepareStateSpansForImport([remote]).Single());
        await WithTenantScopeAsync(async services =>
        {
            (await services.GetRequiredService<IMetadataPublisher>().PublishActivityAsync(
                ImportHelper.PrepareActivitiesForImport([asActivity]), DataSources.NocturneRemoteConnector,
                WriteOrigin.Live)).Should().BeTrue();
            return 0;
        });
        await PublishAsync(DataSources.TConnectSyncConnector, Span(key, start.AddMinutes(5)));

        var rows = await LiveRowsAsync(key, mirroredKey);

        rows.Select(row => (row.Source, row.Key)).Should().BeEquivalentTo(new[]
        {
            (DataSources.NocturneRemoteConnector, mirroredKey),
            (DataSources.TConnectSyncConnector, key),
        });
        (await LiveRowsOfAsync(DataSources.NocturneRemoteConnector, start)).Should().Be(1);
    }

    private async Task<long> LiveRowsOfAsync(string source, DateTime start)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM state_spans
            WHERE tenant_id = @tenant AND source = @source AND start_timestamp = @start AND deleted_at IS NULL
            """, connection);
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("start", start);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<(string Source, string Key, Guid? Group)>> LiveRowsAsync(params string[] keys)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT s.source, s.original_id, l.canonical_id
            FROM state_spans s LEFT JOIN linked_records l ON l.tenant_id = s.tenant_id AND l.record_id = s.id
            WHERE s.tenant_id = @tenant AND s.original_id = ANY(@keys) AND s.deleted_at IS NULL
            """, connection);
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("keys", keys);
        var rows = new List<(string, string, Guid?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        return rows;
    }

    private static StateSpan Span(string? key, DateTime start) => new()
    {
        OriginalId = key,
        Category = StateSpanCategory.Exercise,
        State = "Exercise",
        StartTimestamp = start,
        EndTimestamp = start.AddHours(1),
    };

    private Task PublishAsync(string source, StateSpan span) =>
        WithTenantScopeAsync(async services =>
        {
            (await services.GetRequiredService<IMetadataPublisher>()
                .PublishStateSpansAsync([span], source, WriteOrigin.Live)).Should().BeTrue();
            return 0;
        });

    private Task<IReadOnlyList<StateSpan>> KeyedAsync(string key) =>
        WithTenantScopeAsync(services => services.GetRequiredService<IMetadataPublisher>()
            .GetStateSpansKeyedAsync(StateSpanCategory.Exercise, [key]));

    private async Task InsertAsync(string key, string source, DateTime start)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp)
            VALUES (@id, @tenant, 'Exercise', 'Exercise', @source, @key, @start, @end)
            """, connection);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("start", start);
        command.Parameters.AddWithValue("end", start.AddHours(1));
        await command.ExecuteNonQueryAsync();
    }
}
