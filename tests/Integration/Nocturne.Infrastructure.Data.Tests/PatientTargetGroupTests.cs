using Nocturne.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using static Nocturne.Infrastructure.Data.Tests.ConnectorFoodEntryRaceData;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A person's target group against real Postgres under the runtime role: stored on the patient record, read back,
/// refused when it is not one they can choose, and the default when none is set.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class PatientTargetGroupTests
{
    private readonly RlsCompletenessFixture _fx;

    public PatientTargetGroupTests(RlsCompletenessFixture fx) => _fx = fx;

    private PatientRecordRepository Repository(Guid tenant) =>
        new(new TenantFactory(_fx.AppConnectionString, tenant), NullLogger<PatientRecordRepository>.Instance);

    [Fact]
    public async Task A_tenant_with_no_record_is_judged_as_the_default_group()
    {
        var tenant = await SeedTenantAsync(_fx, "target-group-none");

        (await Repository(tenant).GetTargetPopulationAsync()).Should().Be(TargetGroups.Default);
    }

    [Theory]
    [InlineData(DiabetesPopulation.Elderly)]
    [InlineData(DiabetesPopulation.PregnancyType1)]
    [InlineData(DiabetesPopulation.Pregnancy)]
    public async Task A_chosen_group_is_stored_and_read_back(DiabetesPopulation group)
    {
        var tenant = await SeedTenantAsync(_fx, $"target-group-{group}".ToLowerInvariant());
        var repository = Repository(tenant);

        await repository.SetTargetGroupAsync(group);

        (await repository.GetTargetPopulationAsync()).Should().Be(group);
        await using var db = TestContexts.Context(_fx.AppConnectionString, tenant);
        (await db.PatientRecords.AsNoTracking().ToListAsync()).Should().ContainSingle().Which.TargetGroup.Should().Be(group);
    }

    [Fact]
    public async Task Clearing_the_group_returns_the_person_to_the_default()
    {
        var tenant = await SeedTenantAsync(_fx, "target-group-clear");
        var repository = Repository(tenant);
        await repository.SetTargetGroupAsync(DiabetesPopulation.Elderly);

        await repository.SetTargetGroupAsync(null);

        (await repository.GetTargetPopulationAsync()).Should().Be(TargetGroups.Default);
        await using var db = TestContexts.Context(_fx.AppConnectionString, tenant);
        (await db.PatientRecords.AsNoTracking().ToListAsync()).Should().ContainSingle().Which.TargetGroup.Should().BeNull();
    }

    [Theory]
    [InlineData((DiabetesPopulation)1)]
    [InlineData((DiabetesPopulation)2)]
    [InlineData((DiabetesPopulation)99)]
    public async Task A_group_a_person_cannot_choose_is_refused_and_nothing_is_stored(DiabetesPopulation group)
    {
        var tenant = await SeedTenantAsync(_fx, $"target-group-refused-{(int)group}");
        var repository = Repository(tenant);

        var act = () => repository.SetTargetGroupAsync(group);

        await act.Should().ThrowAsync<InputRefusedException>();
        (await repository.GetTargetPopulationAsync()).Should().Be(TargetGroups.Default);
    }

    [Fact]
    public async Task One_tenants_group_is_not_read_by_another()
    {
        var first = await SeedTenantAsync(_fx, "target-group-first");
        var second = await SeedTenantAsync(_fx, "target-group-second");
        await Repository(first).SetTargetGroupAsync(DiabetesPopulation.Pregnancy);

        (await Repository(second).GetTargetPopulationAsync()).Should().Be(TargetGroups.Default);
    }

    [Fact]
    public async Task A_public_share_cannot_read_the_group_so_the_people_who_ask_it_judge_by_the_default()
    {
        var tenant = await SeedTenantAsync(_fx, "target-group-share");
        await Repository(tenant).SetTargetGroupAsync(DiabetesPopulation.PregnancyType1);

        await using var conn = await _fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        (await CountRecordsAsync(conn, tenant, isShare: false)).Should().Be(1L, "a member of the tenant reads its record");
        (await CountRecordsAsync(conn, tenant, isShare: true)).Should().Be(0L, "a share reads no record, so the group falls back to the default");
    }

    private static async Task<long> CountRecordsAsync(NpgsqlConnection conn, Guid tenant, bool isShare)
    {
        await using (var reader = conn.CreateCommand())
        {
            reader.CommandText =
                "SELECT set_config('app.is_share', @share, false), " +
                "set_config('app.visible_categories', 'glucose.read,treatments.read', false)";
            reader.Parameters.AddWithValue("share", isShare ? "true" : "false");
            await reader.ExecuteNonQueryAsync();
        }

        await using var count = conn.CreateCommand();
        count.CommandText = "SELECT count(*) FROM patient_records WHERE tenant_id = @tid";
        count.Parameters.AddWithValue("tid", tenant);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private sealed class TenantFactory(string connectionString, Guid tenant) : INocturneDbContextFactory
    {
        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(TestContexts.Context(connectionString, tenant));

        public ValueTask<NocturneDbContext> CreateForTenantAsync(Guid tenantId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateForSubjectAsync(Guid subjectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreatePlatformAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<NocturneDbContext> CreateSystemPinnedAsync(Guid tenantId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
