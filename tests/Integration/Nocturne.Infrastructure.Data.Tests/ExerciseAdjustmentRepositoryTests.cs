using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The tenant's exercise choice against real Postgres: the marked list and the opt-out list are stored
/// in their own columns, a save replaces both, and a row without an opt-out column value reads an empty one.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ExerciseAdjustmentRepositoryTests
{
    private static readonly AdjustmentIdentity Target =
        AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null);

    private static readonly AdjustmentIdentity Gym =
        AdjustmentIdentity.Create(AdjustmentKind.Override, "Gym", null, null, null);

    private static readonly AdjustmentIdentity Walk =
        AdjustmentIdentity.Create(AdjustmentKind.Override, "Walk", null, null, null);

    private readonly RlsCompletenessFixture _fx;

    public ExerciseAdjustmentRepositoryTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task A_tenant_that_never_saved_reads_null()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();

        (await NewRepository(scope.ServiceProvider, tenant).GetAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Each_list_is_stored_and_read_back_as_its_own_and_a_save_replaces_both()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var repository = NewRepository(scope.ServiceProvider, tenant);

        await repository.SaveAsync(ExerciseMarks.Of([Target], [Gym]), CancellationToken.None);
        var first = await repository.GetAsync(CancellationToken.None);

        first!.Marked.Should().BeEquivalentTo([Target]);
        first.NotExercise.Should().BeEquivalentTo([Gym]);

        await repository.SaveAsync(ExerciseMarks.Of([Target], [Walk]), CancellationToken.None);
        var second = await repository.GetAsync(CancellationToken.None);

        second!.Marked.Should().BeEquivalentTo([Target]);
        second.NotExercise.Should().BeEquivalentTo([Walk]);

        await repository.SaveAsync(ExerciseMarks.None, CancellationToken.None);
        var cleared = await repository.GetAsync(CancellationToken.None);

        cleared!.Marked.Should().BeEmpty();
        cleared.NotExercise.Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_written_without_the_opt_out_column_reads_an_empty_opt_out_list()
    {
        var tenant = await SeedTenantAsync();
        await using (var conn = await _fx.OpenMigratorConnectionAsync())
        {
            await conn.PinTenantAsync(tenant);
            await conn.ExecuteAsync(
                "INSERT INTO exercise_adjustment_settings (id, tenant_id, marked) VALUES (gen_random_uuid(), @tid, '[]'::jsonb)",
                ("tid", tenant));
        }
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();

        var read = await NewRepository(scope.ServiceProvider, tenant).GetAsync(CancellationToken.None);

        read.Should().NotBeNull();
        read!.Marked.Should().BeEmpty();
        read.NotExercise.Should().BeEmpty();
    }

    private static ExerciseAdjustmentRepository NewRepository(IServiceProvider scope, Guid tenant)
    {
        TenantReaderData.Resolve(scope, tenant);
        return new ExerciseAdjustmentRepository(scope.GetRequiredService<INocturneDbContextFactory>());
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"exercise-{tenant:N}", "exercise-repo-test");
        return tenant;
    }
}
