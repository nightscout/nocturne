using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using static Nocturne.Infrastructure.Data.Tests.ConnectorFoodEntryRaceData;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// Two first writes to a tenant that has no patient record, as two requests would make them, against real
/// Postgres under the runtime role. Each writer is held at its insert until both have read the empty table,
/// so both insert: the one-live-row index lets one insert win, and the other writer applies its change to
/// that row.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class PatientRecordFirstWriteRaceTests
{
    private readonly RlsCompletenessFixture _fx;

    public PatientRecordFirstWriteRaceTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task Two_first_writes_of_different_fields_both_succeed_and_leave_one_live_row_holding_both_changes()
    {
        var tenant = await SeedTenantAsync(_fx, "patient-record-race");
        var (a, b) = Writers(tenant);

        await Task.WhenAll(a.Repository.SetCarbAbsorptionRateAsync(40), b.Repository.SetTakesNoInsulinAsync(true))
            .WaitAsync(Eventually.DefaultPatience);

        var row = await SingleRowAsync(tenant);
        row.CarbAbsorptionRate.Should().Be(40);
        row.TakesNoInsulin.Should().BeTrue();
        (a.Insert.Lost ^ b.Insert.Lost).Should().BeTrue("exactly one insert loses the index");
    }

    [Fact]
    public async Task Two_first_writes_of_one_field_both_succeed_and_the_writer_that_lost_the_index_has_the_last_word()
    {
        var tenant = await SeedTenantAsync(_fx, "patient-record-race-same-field");
        var (a, b) = Writers(tenant);

        await Task.WhenAll(a.Repository.SetCarbAbsorptionRateAsync(30), b.Repository.SetCarbAbsorptionRateAsync(50))
            .WaitAsync(Eventually.DefaultPatience);

        var row = await SingleRowAsync(tenant);
        (a.Insert.Lost ^ b.Insert.Lost).Should().BeTrue("exactly one insert loses the index");
        row.CarbAbsorptionRate.Should().Be(a.Insert.Lost ? 30 : 50);
    }

    private (Writer A, Writer B) Writers(Guid tenant)
    {
        var gate = new InsertGate(writers: 2);
        return (new Writer(_fx.AppConnectionString, tenant, gate), new Writer(_fx.AppConnectionString, tenant, gate));
    }

    private async Task<PatientRecordEntity> SingleRowAsync(Guid tenant)
    {
        await using var db = TestContexts.Context(_fx.AppConnectionString, tenant);
        return (await db.PatientRecords.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
    }

    private sealed class Writer
    {
        public Writer(string connectionString, Guid tenant, InsertGate gate)
        {
            Insert = new GatedInsert(gate);
            Repository = new PatientRecordRepository(
                new GatedFactory(connectionString, tenant, Insert), NullLogger<PatientRecordRepository>.Instance);
        }

        public GatedInsert Insert { get; }

        public PatientRecordRepository Repository { get; }
    }

    /// <summary>Lets every writer's insert through once all of them have reached it.</summary>
    private sealed class InsertGate(int writers)
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == writers)
                _open.TrySetResult();
            return _open.Task;
        }
    }

    /// <summary>Holds the writer's patient record insert at the gate, and notes if the index refused it.</summary>
    private sealed class GatedInsert(InsertGate gate) : DbCommandInterceptor
    {
        public bool Lost { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override Task CommandFailedAsync(
            DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (IsInsert(command))
                Lost = true;
            return Task.CompletedTask;
        }

        private Task HoldAsync(DbCommand command) => IsInsert(command) ? gate.ArriveAsync() : Task.CompletedTask;

        private static bool IsInsert(DbCommand command) =>
            command.CommandText.StartsWith("INSERT INTO patient_records", StringComparison.Ordinal);
    }

    /// <summary>Opens each context of one writer with its interceptor, pinned to the tenant.</summary>
    private sealed class GatedFactory(string connectionString, Guid tenant, GatedInsert insert) : INocturneDbContextFactory
    {
        public ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(TestContexts.Context(connectionString, tenant, [insert]));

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
