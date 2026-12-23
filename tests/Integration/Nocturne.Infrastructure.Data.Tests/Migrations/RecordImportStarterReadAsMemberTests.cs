using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// The backfill of <c>RecordImportStarterReadAsMember</c>, run as the migrator over runs an older version recorded.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RecordImportStarterReadAsMemberTests(RecordImportStarterReadAsMemberTests.Database database)
    : IClassFixture<RecordImportStarterReadAsMemberTests.Database>
{
    public sealed class Database() : MigratedDatabase("import_starter_backfill");

    [Fact]
    public async Task OnlyALiveRunWhoseStarterIsAMemberOfItsTenantIsMarked()
    {
        var (tenant, other) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"starter-{tenant:N}", "starter");
            await conn.SeedTenantAsync(other, $"starter-{other:N}", "starter-other");
        }

        var (member, elsewhere) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Guid live, ended, byStranger, byNobody;
        await using (var db = TestContexts.Context(database.AppConnectionString, other))
        {
            db.Subjects.AddRange(new SubjectEntity { Id = member, Name = "member" }, new SubjectEntity { Id = elsewhere, Name = "elsewhere" });
            db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = other, SubjectId = elsewhere });
            await db.SaveChangesAsync();
        }
        await using (var db = TestContexts.Context(database.AppConnectionString, tenant))
        {
            db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = member });
            var source = new MigrationSourceEntity { Id = Guid.CreateVersion7(), TenantId = tenant, SourceIdentifier = "https://starter.example.invalid" };
            db.MigrationSources.Add(source);
            Guid Run(Guid? starter, DateTime? completedAt = null)
            {
                var run = new MigrationRunEntity
                {
                    Id = Guid.CreateVersion7(),
                    SourceId = source.Id,
                    TenantId = tenant,
                    CreatedAt = DateTime.UtcNow,
                    StartedAt = DateTime.UtcNow,
                    CompletedAt = completedAt,
                    State = completedAt is null ? "Running" : "Completed",
                    StartedBySubjectId = starter,
                };
                db.MigrationRuns.Add(run);
                return run.Id;
            }
            (live, ended, byStranger, byNobody) = (Run(member), Run(member, DateTime.UtcNow), Run(elsewhere), Run(null));
            await db.SaveChangesAsync();
        }

        await NpgsqlTestCommands.ExecuteAsync(database.MigratorConnectionString, RecordImportStarterReadAsMember.BackfillSql);

        await using var check = TestContexts.Context(database.AppConnectionString, tenant);
        (await check.MigrationRuns.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.StarterReadAsMember))
            .Should().BeEquivalentTo(new Dictionary<Guid, bool>
            {
                [live] = true,
                [ended] = false,
                [byStranger] = false,
                [byNobody] = false,
            });
    }
}
