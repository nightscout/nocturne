using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="StateSpanRepository.RestoreCutTreatmentOverridesAsync"/> marks the spans it writes live by
/// its origin and announces a hidden one as hidden, over a migrated PostgreSQL database, where the jsonb containment it reads treatment
/// overrides by runs.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StateSpanRepositoryWriteScopePostgresTests(StateSpanRepositoryWriteScopePostgresTests.Database database)
    : IClassFixture<StateSpanRepositoryWriteScopePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("state_span_write_scope");

    private static readonly DateTime Start = new(2026, 11, 20, 21, 3, 53, DateTimeKind.Utc);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private StateSpanRepository Repository(Guid tenant, IRecordChangePublisher? changes = null) => new(
        new SuppliedContextFactory(() => Context(tenant)),
        Mock.Of<IDuplicateLinker>(),
        new TestAuditActor(),
        NullLogger<StateSpanRepository>.Instance,
        changes);

    private async Task<(Guid Tenant, Guid Span)> SeedCutOverrideAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"write-scope-{tenant:N}", "write-scope-test");
        }

        var cutAt = Start.AddSeconds(1);
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = Start,
            EndTimestamp = cutAt,
            Source = "connector",
            LegacyId = "jogging",
            MetadataJson = """{"collection":"treatments","duration":90}""",
            CreatedAt = Start,
            UpdatedAt = Start,
        };
        await using var seed = Context(tenant);
        seed.StateSpans.Add(span);
        seed.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Timestamp = cutAt,
            SysUpdatedAt = cutAt,
            AidAlgorithm = "Loop",
        });
        await seed.SaveChangesAsync();
        return (tenant, span.Id);
    }

    [Theory]
    [InlineData(WriteOrigin.Live, true)]
    [InlineData(WriteOrigin.Backfill, false)]
    public async Task Restoring_a_cut_override_marks_it_written_live_by_its_origin_alone(WriteOrigin origin, bool marked)
    {
        var (tenant, id) = await SeedCutOverrideAsync();

        var page = await Repository(tenant).RestoreCutTreatmentOverridesAsync(Guid.Empty, 10, origin);

        page.Restored.Should().Be(1);
        await using var db = Context(tenant);
        var row = await db.StateSpans.AsNoTracking().SingleAsync(s => s.Id == id);
        row.EndTimestamp.Should().Be(Start.AddMinutes(90));
        row.WrittenLive.Should().Be(marked);
    }

    [Fact]
    public async Task Restoring_a_hidden_cut_override_is_announced_as_hidden()
    {
        var (tenant, id) = await SeedCutOverrideAsync();
        await using (var db = Context(tenant))
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, primary: null, id);
        var changes = new RecordingRecordChanges();

        await Repository(tenant, changes).RestoreCutTreatmentOverridesAsync(Guid.Empty, 10, WriteOrigin.Live);

        var change = changes.Changes.Should().ContainSingle().Subject;
        change.Updated.Cast<StateSpan>().Should().ContainSingle().Which.RecordId.Should().Be(id);
        change.Hidden.Should().Equal(id);
    }
}
