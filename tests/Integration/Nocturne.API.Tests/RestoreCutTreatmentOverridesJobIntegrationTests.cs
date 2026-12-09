using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>restore-cut-treatment-overrides</c> job gives back their end to treatment override spans that a
/// Loop device status reporting <c>active: false</c> ended early, before the override fold stopped ending
/// them (#5316). Each test stores the treatments and statuses through the write paths, then cuts a span at a
/// status as the old fold did.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RestoreCutTreatmentOverridesJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string JobName = "restore-cut-treatment-overrides";

    private static readonly DateTime Start = new(2026, 11, 20, 21, 3, 53, DateTimeKind.Utc);

    [Fact]
    public async Task A_span_a_status_cut_is_given_back_its_declared_end()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant, [Override("jogging", Start, 90)], [Status("cycle", Start.AddSeconds(1))]);
        await CutAsync(tenant, "jogging", Start.AddSeconds(1));

        await RunJobAsync(tenant);

        var span = (await SpansAsync(tenant))["jogging"];
        span.End.Should().Be(Start.AddMinutes(90));
        span.SupersededById.Should().BeNull("the end is the treatment's own");
    }

    [Fact]
    public async Task A_span_already_at_its_declared_end_is_not_written()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant, [Override("jogging", Start, 90)], [Status("cycle", Start.AddMinutes(90))]);
        var before = (await SpansAsync(tenant))["jogging"];
        before.End.Should().Be(Start.AddMinutes(90));

        await RunJobAsync(tenant);

        (await SpansAsync(tenant))["jogging"].Should().Be(before);
    }

    [Fact]
    public async Task A_span_with_a_following_treatment_override_ends_where_that_one_starts()
    {
        var tenant = await NewTenantAsync();
        var next = Start.AddMinutes(30);
        await StoreAsync(tenant,
            [Override("jogging", Start, 90), Override("pre-meal", next, 60)],
            [Status("cycle", Start.AddSeconds(1))]);
        await CutAsync(tenant, "jogging", Start.AddSeconds(1));
        var following = (await SpansAsync(tenant))["pre-meal"];

        await RunJobAsync(tenant);

        var spans = await SpansAsync(tenant);
        spans["jogging"].End.Should().Be(next);
        spans["jogging"].SupersededById.Should().BeNull();
        spans["pre-meal"].Should().Be(following);
    }

    [Fact]
    public async Task An_indefinite_span_a_status_ended_is_left_as_it_is()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant, [Override("indefinite", Start, null)], [Status("cycle", Start.AddMinutes(20))]);
        await CutAsync(tenant, "indefinite", Start.AddMinutes(20));
        var before = (await SpansAsync(tenant))["indefinite"];

        await RunJobAsync(tenant);

        (await SpansAsync(tenant))["indefinite"].Should().Be(before,
            "an end a status gave an indefinite override cannot be told apart from one an older Loop reported truly");
    }

    [Fact]
    public async Task A_span_that_ends_early_but_not_on_a_device_status_is_left_as_it_is()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant, [Override("jogging", Start, 90)], [Status("cycle", Start.AddSeconds(1))]);
        await CutAsync(tenant, "jogging", Start.AddMinutes(45));
        var before = (await SpansAsync(tenant))["jogging"];

        await RunJobAsync(tenant);

        (await SpansAsync(tenant))["jogging"].Should().Be(before, "no fold ended it, so its end is not shown to be a cut");
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant,
            [Override("jogging", Start, 90), Override("pre-meal", Start.AddMinutes(30), 60), Override("walk", Start.AddHours(3), 45)],
            [Status("cycle", Start.AddSeconds(1)), Status("later", Start.AddHours(3).AddMinutes(2))]);
        await CutAsync(tenant, "jogging", Start.AddSeconds(1));
        await CutAsync(tenant, "walk", Start.AddHours(3).AddMinutes(2));
        await RunJobAsync(tenant);
        var first = await SpansAsync(tenant);
        first["jogging"].End.Should().Be(Start.AddMinutes(30));
        first["walk"].End.Should().Be(Start.AddHours(3).AddMinutes(45));

        await RunJobAsync(tenant);

        (await SpansAsync(tenant)).Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task A_run_cut_short_resumes_from_its_cursor_and_restores_every_span()
    {
        var tenant = await NewTenantAsync();
        await StoreAsync(tenant,
            [Override("jogging", Start, 90), Override("walk", Start.AddHours(3), 45)],
            [Status("cycle", Start.AddSeconds(1)), Status("later", Start.AddHours(3).AddMinutes(2))]);
        await CutAsync(tenant, "jogging", Start.AddSeconds(1));
        await CutAsync(tenant, "walk", Start.AddHours(3).AddMinutes(2));
        var job = new RestoreCutTreatmentOverridesJob(NullLogger<RestoreCutTreatmentOverridesJob>.Instance, pagesPerRun: 1);

        JobCursor? cursor = null;
        JobOutcome outcome;
        var runs = 0;
        do
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
            outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            cursor = (outcome as JobOutcome.Resumed)?.Cursor;
        }
        while (outcome is JobOutcome.Resumed && ++runs < 10);

        outcome.Should().Be(JobOutcome.Done);
        var spans = await SpansAsync(tenant);
        spans["jogging"].End.Should().Be(Start.AddMinutes(90));
        spans["walk"].End.Should().Be(Start.AddHours(3).AddMinutes(45));
    }

    [Fact]
    public void The_job_is_registered_for_every_tenant() =>
        Fixture.Services.GetServices<IScheduledJob>().Should().ContainSingle(j => j.Name == JobName)
            .Which.Enrolment.Should().Be(JobEnrolment.PerTenant);

    private static Treatment Override(string id, DateTime at, double? minutes)
    {
        var treatment = new Treatment
        {
            Id = Key(id),
            EventType = "Temporary Override",
            Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            Reason = id,
            InsulinNeedsScaleFactor = 0.5,
            EnteredBy = "Loop",
        };
        if (minutes is { } duration)
            treatment.DurationOnWire = duration;
        else
            treatment.DurationType = "indefinite";
        return treatment;
    }

    /// <summary>A Loop 3.15 loop-cycle status, which reports the override inactive while one runs.</summary>
    private static DeviceStatus Status(string id, DateTime at) => new()
    {
        Id = Key(id),
        CreatedAt = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        Device = "loop://iPhone",
        Loop = new LoopStatus { Name = "Loop", Timestamp = at.ToString("yyyy-MM-ddTHH:mm:ssZ") },
        Override = new OverrideStatus { Active = false, Timestamp = at.ToString("yyyy-MM-ddTHH:mm:ssZ") },
    };

    /// <summary>A 24-hex record id derived from <paramref name="name"/>, so each test's tenant holds its own rows.</summary>
    private static string Key(string name) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..24].ToLowerInvariant();

    private async Task<TenantContext> NewTenantAsync()
    {
        var slug = "cut-override-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Cut override");
        return new TenantContext(id, slug, "Cut override", true, false);
    }

    private async Task StoreAsync(TenantContext tenant, Treatment[] treatments, DeviceStatus[] statuses)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
        await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>()
            .CreateDeviceStatusesAsync(statuses, null, WriteOrigin.Live);
    }

    /// <summary>Ends the span of treatment <paramref name="id"/> at <paramref name="at"/>, as the fold did before #5318.</summary>
    private async Task CutAsync(TenantContext tenant, string id, DateTime at)
    {
        await using var conn = await OpenPostgresAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE state_spans SET end_timestamp = @at WHERE tenant_id = @tenant AND original_id = @id AND category = 'Override'", conn);
        cmd.Parameters.AddWithValue("at", at);
        cmd.Parameters.AddWithValue("tenant", tenant.TenantId);
        cmd.Parameters.AddWithValue("id", Key(id));
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private sealed record SpanRow(DateTime? End, Guid? SupersededById, DateTime UpdatedAt);

    private async Task<Dictionary<string, SpanRow>> SpansAsync(TenantContext tenant)
    {
        var names = new[] { "jogging", "pre-meal", "walk", "indefinite" }.ToDictionary(Key);
        await using var conn = await OpenPostgresAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT original_id, end_timestamp, superseded_by_id, updated_at FROM state_spans " +
            "WHERE tenant_id = @tenant AND category = 'Override' AND deleted_at IS NULL AND metadata @> '{\"collection\":\"treatments\"}'", conn);
        cmd.Parameters.AddWithValue("tenant", tenant.TenantId);
        var rows = new Dictionary<string, SpanRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(names[reader.GetString(0)], new SpanRow(
                reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetDateTime(3)));
        }

        return rows;
    }

    private async Task RunJobAsync(TenantContext tenant)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        (await job.RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }
}
