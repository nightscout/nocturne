using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="StateSpanRepository.EraseWithdrawnAsync"/> over a migrated PostgreSQL database, where it takes the row
/// and link locks that order it against an edit and a repick in flight.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StateSpanRepositoryEraseWithdrawnPostgresTests(StateSpanRepositoryEraseWithdrawnPostgresTests.Database database)
    : IClassFixture<StateSpanRepositoryEraseWithdrawnPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("state_span_erase");

    private const string Key = "65f0a1b2c3d4e5f601234571";
    private static readonly DateTime Start = new(2026, 11, 20, 21, 0, 0, DateTimeKind.Utc);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private StateSpanRepository Repository(Guid tenant, IAuditContext? actor = null)
    {
        actor ??= new TestAuditActor { AuthType = "ApiSecret", Endpoint = "PUT /api/v3/devicestatus/1" };
        return new StateSpanRepository(
            new SuppliedContextFactory(() => Context(tenant).AttributedTo(actor)),
            Mock.Of<IDuplicateLinker>(),
            actor,
            NullLogger<StateSpanRepository>.Instance);
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"erase-{tenant:N}", "erase-test");
        return tenant;
    }

    /// <summary>Stores a span with its own duplicate link and the audit row of its creation.</summary>
    private async Task<(Guid Span, Guid Canonical)> SeedSpanAsync(Guid tenant, DateTime? deletedAt)
    {
        var (span, canonical) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var db = Context(tenant);
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = span,
            TenantId = tenant,
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = Start,
            Source = "loop://phone",
            LegacyId = Key,
            MetadataJson = """{"name":"Exercise"}""",
            DeletedAt = deletedAt,
        });
        db.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CanonicalId = canonical,
            RecordType = RecordTypeKeys.Key(RecordType.StateSpan),
            RecordId = span,
            DataSource = "loop://phone",
            IsPrimary = true,
            SysCreatedAt = Start,
        });
        db.MutationAuditLog.Add(AuditRow(tenant, span, "create", "POST /api/v1/devicestatus"));
        await db.SaveChangesAsync();
        return (span, canonical);
    }

    private static MutationAuditLogEntity AuditRow(Guid tenant, Guid span, string action, string endpoint) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        EntityType = "StateSpan",
        EntityId = span,
        Action = action,
        ChangesJson = """{"state":"Custom"}""",
        Endpoint = endpoint,
        CreatedAt = Start,
    };

    private async Task<bool> IsStoredAsync(Guid tenant, Guid span)
    {
        await using var db = Context(tenant);
        return await db.StateSpans.IncludingDeleted().AnyAsync(s => s.Id == span);
    }

    private async Task<List<MutationAuditLogEntity>> AuditedAsync(Guid tenant, Guid span)
    {
        await using var db = Context(tenant);
        return await db.MutationAuditLog.AsNoTracking().Where(a => a.EntityId == span).ToListAsync();
    }

    [Fact]
    public async Task An_edit_in_flight_when_the_erase_starts_keeps_the_span_and_its_audited_values()
    {
        var tenant = await SeedTenantAsync();
        var (span, _) = await SeedSpanAsync(tenant, Start.AddHours(1));
        await using var edit = Context(tenant);
        await using var transaction = await edit.Database.BeginTransactionAsync();
        await edit.StateSpans.IncludingDeleted().Where(s => s.Id == span)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndTimestamp, Start.AddMinutes(5)));
        edit.MutationAuditLog.Add(AuditRow(tenant, span, "update", "PUT /api/v4/state-spans/1"));
        await edit.SaveChangesAsync();

        var erase = Task.Run(() => Repository(tenant).EraseWithdrawnAsync(span));
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, erase);
        await transaction.CommitAsync();

        (await erase.WaitAsync(Eventually.DefaultPatience)).Should().BeFalse();
        (await IsStoredAsync(tenant, span)).Should().BeTrue();
        (await AuditedAsync(tenant, span)).Should().HaveCount(2).And.OnlyContain(a => a.ChangesJson != null);
    }

    /// <summary>
    /// A repick locks the group's links and then writes its rows. The erase waits for the links before it takes the
    /// row, so the repick can still write it.
    /// </summary>
    [Fact]
    public async Task The_erase_waits_for_the_links_of_the_group_before_it_locks_the_row()
    {
        var tenant = await SeedTenantAsync();
        var (span, canonical) = await SeedSpanAsync(tenant, Start.AddHours(1));
        await using var repick = Context(tenant);
        await using var transaction = await repick.Database.BeginTransactionAsync();
        await DuplicateGroupPrimaries.LockGroupsAsync(repick, RecordType.StateSpan, [canonical], default);

        var erase = Task.Run(() => Repository(tenant).EraseWithdrawnAsync(span));
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, erase);
        var written = await repick.StateSpans.IncludingDeleted().Where(s => s.Id == span)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.UpdatedAt, Start.AddHours(2)));
        await transaction.CommitAsync();

        written.Should().Be(1);
        (await erase.WaitAsync(Eventually.DefaultPatience)).Should().BeTrue();
        (await IsStoredAsync(tenant, span)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_erase_takes_the_link_and_the_audited_values_and_is_recorded_unless_the_system_did_it(bool bySystem)
    {
        var tenant = await SeedTenantAsync();
        var (span, _) = await SeedSpanAsync(tenant, Start.AddHours(1));

        (await Repository(tenant, bySystem ? new TestAuditActor { IsSystem = true } : null).EraseWithdrawnAsync(span))
            .Should().BeTrue();

        (await IsStoredAsync(tenant, span)).Should().BeFalse();
        await using var db = Context(tenant);
        (await db.LinkedRecords.AnyAsync(l => l.RecordId == span)).Should().BeFalse();
        var audited = await AuditedAsync(tenant, span);
        audited.Should().OnlyContain(a => a.ChangesJson == null);
        string[] expected = bySystem ? ["create"] : ["create", "permanent_delete"];
        audited.Select(a => a.Action).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task An_erase_takes_the_span_named_and_not_one_of_its_key_deleted_later()
    {
        var tenant = await SeedTenantAsync();
        var (named, _) = await SeedSpanAsync(tenant, Start.AddHours(1));
        var (later, _) = await SeedSpanAsync(tenant, Start.AddHours(2));

        (await Repository(tenant).EraseWithdrawnAsync(named)).Should().BeTrue();

        (await IsStoredAsync(tenant, named)).Should().BeFalse();
        (await IsStoredAsync(tenant, later)).Should().BeTrue();
    }

    [Fact]
    public async Task A_live_span_is_not_erased()
    {
        var tenant = await SeedTenantAsync();
        var (span, _) = await SeedSpanAsync(tenant, deletedAt: null);

        (await Repository(tenant).EraseWithdrawnAsync(span)).Should().BeFalse();

        (await IsStoredAsync(tenant, span)).Should().BeTrue();
    }
}
