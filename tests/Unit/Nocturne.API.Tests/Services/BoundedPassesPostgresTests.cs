using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services;
using Nocturne.API.Tests.Reports;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Translations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Translations;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services;

/// <summary>Passes over stored rows whose bounds are SQL: a sum and a walk that skips empty weeks.</summary>
[Trait("Category", "Integration")]
public class BoundedPassesPostgresTests(BoundedPassesPostgresTests.Database database)
    : IClassFixture<BoundedPassesPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("bounded_passes");

    private readonly StatementRecorder _statements = new();

    private async Task<(INocturneDbContextFactory Contexts, Guid Tenant)> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await connection.OpenAsync();
            await connection.SeedTenantAsync(tenant, $"t-{tenant:N}", "bounded-passes");
        }

        var factory = new Mock<INocturneDbContextFactory>();
        factory.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new NocturneDbContext(TestContexts.Options(database.AppConnectionString, [_statements])) { TenantId = tenant });
        return (factory.Object, tenant);
    }

    [Fact]
    public async Task TheStoredTextOfDrafts_IsSummedOverEveryLocale()
    {
        var (contexts, tenant) = await TenantAsync();
        var subject = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO subjects (id, name, username, is_active, is_system_subject, created_at, updated_at, approval_status) VALUES (@id, 'T', @name, true, false, now(), now(), 'Approved')",
                connection);
            insert.Parameters.AddWithValue("id", subject);
            insert.Parameters.AddWithValue("name", $"t-{subject:N}");
            await insert.ExecuteNonQueryAsync();
        }

        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subject, TenantId = tenant };
        var drafts = new TranslationDraftService(
            contexts, new HttpContextAccessor { HttpContext = http }, Mock.Of<ITranslationContributionService>());
        const int length = 8_000;
        const int entries = (int)(TranslationDraftService.MaxCharactersPerSubject / (2 * length));
        TranslationEntryDto Entry(string id) => new() { MsgId = id, Translations = [new string('a', length), new string('é', length)] };

        await drafts.UpsertDraftsAsync("fr", [.. Enumerable.Range(0, entries - 2).Select(i => Entry($"{i:000}"))]);
        var over = () => drafts.UpsertDraftsAsync("de", [Entry("one-more")]);

        await drafts.UpsertDraftsAsync("de", [new TranslationEntryDto { MsgId = "small", Translations = ["klein"] }]);
        await over.Should().NotThrowAsync();
        await drafts.Awaiting(d => d.UpsertDraftsAsync("de", [Entry("two-more")])).Should().ThrowAsync<TranslationDraftLimitExceededException>();
    }

    [Fact]
    public async Task ALoopProfileDatedYearOne_StampsEachSnapshotAndPassesOverTheEmptyWeeks()
    {
        var (contexts, _) = await TenantAsync();
        var snapshots = new[] { new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc) };
        var from = new DateTime(1, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = await contexts.CreateAsync())
        {
            db.TherapySettings.Add(new TherapySettingsEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = from, ProfileName = "Default", LoopSettingsJson = """{"dosingEnabled": true}""",
            });
            db.ApsSnapshots.AddRange(snapshots.Select(at => new ApsSnapshotEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = at, AidAlgorithm = nameof(AidAlgorithm.Loop),
            }));
            await db.SaveChangesAsync();
        }

        var repository = new ApsSnapshotRepository(contexts, Mock.Of<IAuditContext>(), NullLogger<ApsSnapshotRepository>.Instance);

        (await repository.StampLoopClosedLoopAsync(from, to: null)).Should().Be(3);

        _statements.All.Count(sql => sql.Contains("UPDATE aps_snapshots")).Should().Be(3);
        await using var after = await contexts.CreateAsync();
        (await after.ApsSnapshots.Select(s => s.ClosedLoop).ToListAsync()).Should().Equal(true, true, true);
    }
}
