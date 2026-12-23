using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// A write whose commit landed but reported failure is replayed by the execution strategy, and the
/// replay finds the work already done. The caller must still be told what the first attempt wrote.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LostCommitAcknowledgementTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-1651-000000000001");
    private static readonly DateTime T0 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly FirstTransactionFault _fault = new(TransactionFault.AfterCommit);
    private readonly NocturneDbContext _retrying;

    public LostCommitAcknowledgementTests()
    {
        _retrying = new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, _fault))
        {
            TenantId = TenantId,
        };
    }

    public void Dispose()
    {
        _retrying.Dispose();
        _db.Dispose();
    }

    private void SeedBoluses(int count)
    {
        using var seed = _db.CreateContext();
        seed.Boluses.AddRange(Enumerable.Range(0, count).Select(i => new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = T0.AddMinutes(i),
            DataSource = "synthetic",
            Insulin = 1.0,
        }));
        seed.SaveChanges();
    }

    [Fact]
    public async Task Device_status_extras_bulk_create_reports_the_rows_the_first_attempt_inserted()
    {
        var repository = new DeviceStatusExtrasRepository(
            new TestNocturneDbContextFactory(_retrying), new SystemAuditContext(),
            NullLogger<DeviceStatusExtrasRepository>.Instance);

        var written = await repository.BulkCreateAsync(
            [
                new DeviceStatusExtras { Timestamp = T0, CorrelationId = Guid.NewGuid() },
                new DeviceStatusExtras { Timestamp = T0.AddMinutes(5), CorrelationId = Guid.NewGuid() },
            ],
            WriteOrigin.Live);

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        var stored = await check.DeviceStatusExtras.AsNoTracking().Select(e => e.CorrelationId).ToListAsync();
        written.Select(w => w.CorrelationId).Should().BeEquivalentTo(stored).And.HaveCount(2);
    }

    [Fact]
    public async Task A_hard_delete_reports_the_rows_the_first_attempt_deleted()
    {
        SeedBoluses(2);

        var count = await _retrying.AuditedExecuteDeleteAsync(_retrying.Boluses, new TestAuditActor());

        _fault.Fired.Should().BeTrue();
        await using var check = _db.CreateContext();
        (await check.Boluses.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        count.Should().Be(2);
    }

    private Guid SeedSubject()
    {
        var subject = Guid.CreateVersion7();
        using var seed = _db.CreateContext();
        seed.Subjects.Add(new SubjectEntity { Id = subject, Name = "maker" });
        seed.SaveChanges();
        return subject;
    }

    private static NewOAuthGrant Made(Guid maker) =>
        new(null, maker, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "made", "made-hash", null, T0.AddDays(1), false);

    private static CredentialMaker Maker(Guid maker) => new(maker, null, ReadAsMember: false);

    private async Task<List<Guid>> StoredGrantsAsync()
    {
        await using var check = _db.CreateContext();
        return await check.OAuthGrants.AsNoTracking().Select(g => g.Id).ToListAsync();
    }

    [Fact]
    public async Task A_grant_a_member_made_is_stored_once_and_its_id_returned()
    {
        var maker = SeedSubject();

        var id = await new OAuthGrantRepository(new TestNocturneDbContextFactory(_retrying))
            .CreateMadeAsync(Made(maker), Maker(maker), CancellationToken.None);

        _fault.Fired.Should().BeTrue();
        (await StoredGrantsAsync()).Should().Equal(id);
    }

    [Fact]
    public async Task A_grant_inserted_on_a_unit_judged_by_whether_it_landed_is_stored_once()
    {
        var maker = SeedSubject();
        await using var unit = DbUnitOfWork.Own(_retrying);
        var grants = new OAuthGrantRepository(unit);

        var id = await unit.CommitAsync(async token =>
        {
            var created = await grants.CreateMadeAsync(Made(maker), Maker(maker), token);
            await unit.Context.SaveChangesAsync(token);
            return created;
        }, grants.LandedAsync);

        _fault.Fired.Should().BeTrue();
        (await StoredGrantsAsync()).Should().Equal(id);
    }
}
