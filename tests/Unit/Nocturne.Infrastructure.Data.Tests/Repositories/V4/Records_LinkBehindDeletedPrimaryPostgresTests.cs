// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (put in Repositories/V4/)
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A dose stays readable when its other source's copy is deleted while the two are being linked.</summary>
[Trait("Category", "Integration")]
public class Records_LinkBehindDeletedPrimaryPostgresTests(Records_LinkBehindDeletedPrimaryPostgresTests.Database database)
    : IClassFixture<Records_LinkBehindDeletedPrimaryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("link_behind_deleted");

    /// <summary>Runs the rival once, after the linker planned its links and before it stores them.</summary>
    private sealed class BeforeLinksAreSaved(Func<Task> rival) : SaveChangesInterceptor
    {
        private Func<Task>? _rival = rival;

        public bool Interrupted => _rival is null;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<LinkedRecordEntity>().Any(e => e.State == EntityState.Added)
                && Interlocked.Exchange(ref _rival, null) is { } delete)
                await delete();
            return result;
        }
    }

    private SuppliedContextFactory Contexts(Guid tenant, params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, tenant, interceptors, _ => { }));

    private BolusRepository Repository(Guid tenant, params IInterceptor[] linkerInterceptors) => new(
        Contexts(tenant),
        new DuplicateLinker(Contexts(tenant, linkerInterceptors), NullLogger<DuplicateLinker>.Instance),
        new TestAuditActor { IsSystem = true }, NullLogger<BolusRepository>.Instance);

    private static Bolus Dose(string source, string id) => new()
    {
        Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
        DataSource = source, LegacyId = id, SyncIdentifier = id, Insulin = 4,
    };

    // The second copy must not outrank the first (Glooko is a relay, MyLife is not): a copy that outranks the primary
    // has its group picked again after the insert, which finds the delete.
    [Theory]
    [InlineData(false)] // control: the delete comes after the link, and the copy is promoted
    [InlineData(true)]
    public async Task The_remaining_copy_is_read(bool overlapping)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"link-{tenant:N}", "link-behind-deleted-test");
        }

        var plain = Repository(tenant);
        await plain.CreateAsync(Dose(DataSources.MyLifeConnector, "p"), WriteOrigin.Live);
        Task DeleteFirst() => Repository(tenant).DeleteFromSourceAsync(DataSources.MyLifeConnector, ["p"], WriteOrigin.Live);

        var gate = new BeforeLinksAreSaved(DeleteFirst);
        var second = overlapping ? Repository(tenant, gate) : plain;
        var stored = await second.CreateAsync(Dose(DataSources.GlookoConnector, "q"), WriteOrigin.Live);
        if (overlapping)
            gate.Interrupted.Should().BeTrue();
        else
            await DeleteFirst();

        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        var hidden = await db.Boluses.AsNoTracking().Where(b => b.Id == stored.Id)
            .Select(b => b.IsDuplicate).SingleAsync();
        hidden.Should().BeFalse("it is the only live copy of the dose");
    }
}
