// Target project: tests/Integration/Nocturne.Infrastructure.Data.Tests/Nocturne.Infrastructure.Data.Tests.csproj (folder Migrations)
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>Runs the two passes in the order an upgrade runs them, over an edit recorded before both.</summary>
[Trait("Category", "Integration")]
public class RecommendationEditLostTests(RecommendationEditLostTests.Database database)
    : IClassFixture<RecommendationEditLostTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("recommendation_edit_lost");

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"lost-{_tenant:N}", "Lost");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [new MutationAuditInterceptor()], _ => { });

    [Theory]
    [InlineData(DataSources.NightscoutConnector)]
    [InlineData(DataSources.MyLifeConnector)]
    [InlineData(DataSources.TConnectSyncConnector)]
    public async Task A_recommendation_a_person_changed_is_kept_and_marked(string source)
    {
        var row = new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(), Timestamp = Noon, DataSource = source, LegacyId = $"calc_{Guid.NewGuid():N}", InsulinRecommendation = 1,
        };
        await using (var db = Context())
        {
            db.Add(row);
            await db.ActingAs(new TestAuditActor { IsSystem = true }).SaveChangesAsync();
            row.InsulinRecommendation = 2;
            await db.ActingAs(new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = "SessionCookie", TokenId = Guid.NewGuid() }).SaveChangesAsync();
            // What a build without the marks stored.
            await db.Database.ExecuteSqlAsync($"UPDATE bolus_calculations SET edited_fields = NULL WHERE id = {row.Id}");
        }

        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            foreach (var sql in new[] { StoreTheWholeRecommendation.UpSql(), MarkEarlierEditsOfReadingsAndCalculations.MarkSql })
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using var read = Context();
        var stored = await read.BolusCalculations.AsNoTracking().SingleAsync(c => c.Id == row.Id);
        new[] { stored.InsulinRecommendation, stored.InsulinRecommendationForCarbs, stored.InsulinRecommendationForCorrection }
            .Should().Contain(2d, "the person's value stays on the row");
        stored.EditedFields.Should().Contain("InsulinRecommendation", "a later sync must not undo it");
    }
}
