using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An override span the dedup linker flagged a duplicate is hidden from the spans the override fold reads,
/// but it still holds its original id in <c>ix_state_spans_tenant_legacy_id</c>. A re-sent status keyed to
/// that span finds itself uncovered, moves the next span back onto itself and keys it with the hidden
/// span's id.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class DuplicateOverrideSpanRekeyTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Device = "loop://iPhone";
    private const string HiddenKey = "69e95d0466ca00640466feda";
    private const string NextKey = "69e9753a66ca00b18266fef0";
    private static readonly DateTime At = new(2026, 4, 22, 23, 43, 0, DateTimeKind.Utc);
    private static readonly DateTime NextAt = At.AddMinutes(5);
    private static readonly DateTime End = At.AddHours(2);

    private static DeviceStatus Status(string id, DateTime at, bool withOverride) => new()
    {
        Id = id,
        CreatedAt = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        Device = Device,
        Loop = new LoopStatus { Name = "Loop", Timestamp = at.ToString("yyyy-MM-ddTHH:mm:ssZ") },
        Override = withOverride
            ? new OverrideStatus { Active = true, Name = "Exercise", Multiplier = 0.6, Timestamp = at.ToString("yyyy-MM-ddTHH:mm:ssZ") }
            : null,
    };

    [Fact]
    public async Task ResentStatus_KeyedToADuplicateFlaggedSpan_DoesNotRekeyTheNextSpanOntoIt()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await DecomposedRows.TruncateAsync(conn, ["aps_snapshots", "pump_snapshots", "uploader_snapshots", "device_status_extras", "sensor_state_reports", "state_spans", "devices", "patient_devices"]);
        }

        await WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IDeviceStatusService>().ImportDeviceStatusesAsync(
                [Status(NextKey, NextAt, withOverride: false), Status(HiddenKey, At, withOverride: false)], null);
            return 0;
        });

        await using (var conn = await OpenPostgresAsync())
        {
            await InsertSpanAsync(conn, HiddenKey, At, isDuplicate: true);
            await InsertSpanAsync(conn, NextKey, NextAt, isDuplicate: false);
        }

        var resend = () => WithTenantScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(
                [Status(NextKey, NextAt, withOverride: true), Status(HiddenKey, At, withOverride: true)],
                "nightscout-connector", WriteOrigin.Backfill);
            return 0;
        });

        await resend.Should().NotThrowAsync();
    }

    private async Task InsertSpanAsync(NpgsqlConnection conn, string originalId, DateTime start, bool isDuplicate)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO state_spans (id, tenant_id, category, state, source, metadata, original_id, start_timestamp, end_timestamp, is_duplicate) " +
            "VALUES (@id, @tenant, 'Override', 'Custom', @source, @metadata::jsonb, @originalId, @start, @end, @duplicate)", conn);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("tenant", Fixture.TenantId);
        cmd.Parameters.AddWithValue("source", Device);
        cmd.Parameters.AddWithValue("metadata", """{"name": "Exercise", "collection": "devicestatus", "multiplier": 0.6}""");
        cmd.Parameters.AddWithValue("originalId", originalId);
        cmd.Parameters.AddWithValue("start", start);
        cmd.Parameters.AddWithValue("end", End);
        cmd.Parameters.AddWithValue("duplicate", isDuplicate);
        await cmd.ExecuteNonQueryAsync();
    }
}
