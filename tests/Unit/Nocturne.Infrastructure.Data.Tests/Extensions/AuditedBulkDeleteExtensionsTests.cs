using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Tests.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// These helpers append audit rows themselves rather than through
/// <c>MutationAuditInterceptor</c>, so they carry their own copy of the system/unattributed
/// skip of per-row rows. A connector's reconcile sweep (<c>SoftDeleteAbsentBySourceAndDateRangeAsync</c>)
/// runs through here on every sync and was writing one actorless audit row per swept record; a system
/// soft delete now writes the one summary row of the call instead.
/// </summary>
[Trait("Category", "Unit")]
public class AuditedBulkDeleteExtensionsTests : IDisposable
{
    private const string Scope = "data_source=test-connector";

    private readonly DbConnection _connection;
    private readonly Guid _tenantId = Guid.CreateVersion7();

    public AuditedBulkDeleteExtensionsTests()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        TestNocturneDbContext.CreateSchema(connection);
        _connection = connection;

        using var context = CreateContext();
        context.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "test" });
        context.SaveChanges();
    }

    public void Dispose()
    {
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private TestNocturneDbContext CreateContext(StatementRecorder? recorder = null)
    {
        var builder = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite(_connection)
            .EnableSensitiveDataLogging();

        if (recorder is not null)
            builder.AddInterceptors(recorder);

        var context = new TestNocturneDbContext(builder.Options);
        context.TenantId = _tenantId;
        return context;
    }

    private async Task<Guid> SeedAsync(string name = "SweepMe")
    {
        await using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = name,
            Value = 1
        };
        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();
        return entity.Id;
    }

    private async Task SeedManyAsync(int count)
    {
        await using var context = CreateContext();
        for (var i = 0; i < count; i++)
        {
            context.TestAuditables.Add(new TestAuditableEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenantId,
                Name = "SweepMe",
                Value = i
            });
        }
        await context.SaveChangesAsync();
    }

    private static TestAuditActor User() => new() { SubjectName = "tester", AuthType = "SessionCookie" };

    private static (int Count, string Scope) ReadSummary(string? changesJson)
    {
        using var doc = JsonDocument.Parse(changesJson!);
        return (doc.RootElement.GetProperty("count").GetInt32(),
            doc.RootElement.GetProperty("scope").GetString()!);
    }

    /// <summary>The one <c>bulk_delete</c> row a system delete writes: the count and scope, and no actor.</summary>
    private static async Task<(int Count, string Scope)> SystemSummaryAsync(NocturneDbContext verify)
    {
        var log = await verify.Set<MutationAuditLogEntity>().SingleAsync();
        log.Action.Should().Be("bulk_delete");
        log.EntityId.Should().BeNull();
        log.EntityType.Should().Be("TestAuditable");
        log.ActorSubjectId.Should().BeNull();
        log.ActorName.Should().BeNull();
        return ReadSummary(log.ChangesJson);
    }

    [Fact]
    public async Task AuditedSoftDelete_SystemAuditContext_WritesOneSystemSummaryRow()
    {
        var id = await SeedAsync();

        await using var context = CreateContext();
        var deleted = await context.AuditedSoftDeleteAsync(
            context.TestAuditables.Where(e => e.Id == id),
            SystemAuditContext.ForService("connector:nightscout"),
            Scope);

        deleted.Should().Be(1);

        await using var verify = CreateContext();
        var row = await verify.TestAuditables.IncludingDeleted().SingleAsync(e => e.Id == id);
        row.DeletedAt.Should().NotBeNull();
        verify.Entry(row).Property("DeletedByUser").CurrentValue.Should().Be(false);
        (await SystemSummaryAsync(verify)).Should().Be((1, Scope));
    }

    [Fact]
    public async Task AuditedSoftDelete_SystemAuditContext_MaterializesNothing()
    {
        await SeedManyAsync(5);
        var recorder = new StatementRecorder();

        await using var context = CreateContext(recorder);
        var deleted = await context.AuditedSoftDeleteAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            SystemAuditContext.ForService("connector:nightscout"),
            Scope);

        deleted.Should().Be(5);
        recorder.Count("SELECT").Should().Be(0);
    }

    [Fact]
    public async Task AuditedSoftDelete_NullAuditContext_WritesOneSystemSummaryRow()
    {
        var id = await SeedAsync();

        await using var context = CreateContext();
        var deleted = await context.AuditedSoftDeleteAsync(
            context.TestAuditables.Where(e => e.Id == id),
            auditContext: null,
            Scope);

        deleted.Should().Be(1);

        await using var verify = CreateContext();
        var row = await verify.TestAuditables.IncludingDeleted().SingleAsync(e => e.Id == id);
        row.DeletedAt.Should().NotBeNull();
        (await SystemSummaryAsync(verify)).Should().Be((1, Scope));
    }

    [Fact]
    public async Task AuditedSoftDelete_UserAuditContext_WritesOneSummaryRowAndFlagsDeletedByUser()
    {
        await SeedManyAsync(3);

        await using var context = CreateContext();
        var deleted = await context.AuditedSoftDeleteAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            User(),
            Scope);

        deleted.Should().Be(3);

        await using var verify = CreateContext();
        foreach (var row in await verify.TestAuditables.IncludingDeleted().ToListAsync())
            verify.Entry(row).Property("DeletedByUser").CurrentValue.Should().Be(true);

        var log = await verify.Set<MutationAuditLogEntity>().SingleAsync();
        log.Action.Should().Be("bulk_delete");
        log.EntityId.Should().BeNull();
        log.EntityType.Should().Be("TestAuditable");
        log.AuthType.Should().Be("SessionCookie");
        log.ActorName.Should().Be("tester");
        ReadSummary(log.ChangesJson).Should().Be((3, Scope));
    }

    [Fact]
    public async Task AuditedSoftDelete_MatchesNothing_WritesNoAuditRow()
    {
        await using var context = CreateContext();
        var deleted = await context.AuditedSoftDeleteAsync(
            context.TestAuditables.Where(e => e.Name == "Absent"),
            User(),
            Scope);

        deleted.Should().Be(0);
        (await context.Set<MutationAuditLogEntity>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AuditedSoftDeleteWithEntities_UnderCap_ReturnsEntitiesWithPerRowAuditRows()
    {
        await SeedManyAsync(AuditedBulkDeleteExtensions.BroadcastMaterializationCap);

        await using var context = CreateContext();
        var result = await context.AuditedSoftDeleteWithEntitiesAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            User(),
            Scope);

        result.Count.Should().Be(AuditedBulkDeleteExtensions.BroadcastMaterializationCap);
        result.Entities.Should().HaveCount(AuditedBulkDeleteExtensions.BroadcastMaterializationCap);
        result.Collapsed.Should().BeFalse();

        await using var verify = CreateContext();
        var logs = await verify.Set<MutationAuditLogEntity>().ToListAsync();
        logs.Should().HaveCount(AuditedBulkDeleteExtensions.BroadcastMaterializationCap);
        logs.Should().OnlyContain(l => l.Action == "delete" && l.EntityId != null);
    }

    [Fact]
    public async Task AuditedSoftDeleteWithEntities_UnderCap_SystemAuditContext_WritesOneSummaryRowAndNoPerRowRows()
    {
        await SeedManyAsync(3);

        await using var context = CreateContext();
        var result = await context.AuditedSoftDeleteWithEntitiesAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            SystemAuditContext.ForService("connector:nightscout"),
            Scope);

        result.Count.Should().Be(3);
        result.Entities.Should().HaveCount(3, "the caller still broadcasts each record");

        await using var verify = CreateContext();
        (await SystemSummaryAsync(verify)).Should().Be((3, Scope));
    }

    [Fact]
    public async Task AuditedSoftDeleteWithEntities_UnderCap_UserAuditContext_WritesARowPerRecordAndNoSummary()
    {
        var ids = new[] { await SeedAsync(), await SeedAsync() };

        await using var context = CreateContext();
        await context.AuditedSoftDeleteWithEntitiesAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"), User(), Scope);

        await using var verify = CreateContext();
        var logs = await verify.Set<MutationAuditLogEntity>().ToListAsync();
        logs.Should().OnlyContain(l => l.Action == "delete" && l.ActorName == "tester");
        logs.Select(l => l.EntityId).Should().BeEquivalentTo(ids.Cast<Guid?>());
    }

    private async Task<int> AllowReimportOfAUserTombstoneAsync(IAuditContext actor)
    {
        var id = await SeedAsync();
        await using (var user = CreateContext())
            await user.AuditedSoftDeleteAsync(user.TestAuditables.Where(e => e.Id == id), User(), Scope);
        await using (var clear = CreateContext())
            await clear.Set<MutationAuditLogEntity>().ExecuteDeleteAsync();

        await using var context = CreateContext();
        return await context.AuditedAllowReimportAsync(
            context.TestAuditables.IncludingDeleted().Where(e => e.Id == id), actor, Scope);
    }

    [Fact]
    public async Task AuditedAllowReimport_SystemAuditContext_WritesNoAuditRow()
    {
        (await AllowReimportOfAUserTombstoneAsync(SystemAuditContext.ForService("connector:nightscout"))).Should().Be(1);

        await using var verify = CreateContext();
        (await verify.Set<MutationAuditLogEntity>().CountAsync()).Should().Be(0, "only a soft delete's summary is written for the system");
    }

    [Fact]
    public async Task AuditedAllowReimport_UserAuditContext_WritesOneSummaryRow()
    {
        (await AllowReimportOfAUserTombstoneAsync(User())).Should().Be(1);

        await using var verify = CreateContext();
        var log = await verify.Set<MutationAuditLogEntity>().SingleAsync();
        log.Action.Should().Be("allow_reimport");
        log.ActorName.Should().Be("tester");
        ReadSummary(log.ChangesJson).Should().Be((1, Scope));
    }

    [Fact]
    public async Task AuditedSoftDeleteWithEntities_OverCap_CollapsesToOneSummaryRow()
    {
        var total = AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 1;
        await SeedManyAsync(total);

        await using var context = CreateContext();
        var result = await context.AuditedSoftDeleteWithEntitiesAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            User(),
            Scope);

        result.Count.Should().Be(total);
        result.Entities.Should().BeEmpty();
        result.Collapsed.Should().BeTrue();

        await using var verify = CreateContext();
        var log = await verify.Set<MutationAuditLogEntity>().SingleAsync();
        log.Action.Should().Be("bulk_delete");
        log.EntityId.Should().BeNull();
        ReadSummary(log.ChangesJson).Should().Be((total, Scope));
        (await verify.TestAuditables.IncludingDeleted().CountAsync(e => e.DeletedAt != null)).Should().Be(total);
    }

    [Fact]
    public async Task AuditedExecuteDelete_SystemAuditContext_DeletesWithoutAuditRows()
    {
        var id = await SeedAsync();

        await using var context = CreateContext();
        var deleted = await context.AuditedExecuteDeleteAsync(
            context.TestAuditables.Where(e => e.Id == id),
            SystemAuditContext.ForService("connector:nightscout"));

        deleted.Should().Be(1);

        await using var verify = CreateContext();
        (await verify.TestAuditables.AnyAsync(e => e.Id == id)).Should().BeFalse();
        (await verify.Set<MutationAuditLogEntity>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AuditedExecuteDelete_SystemAuditContext_MaterializesNothing()
    {
        await SeedManyAsync(5);
        var recorder = new StatementRecorder();

        await using var context = CreateContext(recorder);
        var deleted = await context.AuditedExecuteDeleteAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            SystemAuditContext.ForService("connector:nightscout"));

        deleted.Should().Be(5);
        recorder.Count("SELECT").Should().Be(0);
        recorder.Count("DELETE").Should().Be(1);
    }

    [Fact]
    public async Task AuditedExecuteDelete_UserAuditContext_WritesAuditRow()
    {
        var id = await SeedAsync();

        await using var context = CreateContext();
        await context.AuditedExecuteDeleteAsync(
            context.TestAuditables.Where(e => e.Id == id),
            User());

        await using var verify = CreateContext();
        var log = await verify.Set<MutationAuditLogEntity>().SingleAsync();
        log.Action.Should().Be("delete");
        log.EntityId.Should().Be(id);
        log.AuthType.Should().Be("SessionCookie");
    }

    [Fact]
    public async Task AuditedExecuteDelete_MoreRowsThanOnePage_PagesAndSnapshotsEveryRow()
    {
        const int total = 1500;
        await SeedManyAsync(total);
        var keptId = await SeedAsync("Keep");
        var recorder = new StatementRecorder();

        await using var context = CreateContext(recorder);
        var deleted = await context.AuditedExecuteDeleteAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"),
            User());

        deleted.Should().Be(total);
        recorder.Count("DELETE").Should().Be(2);
        recorder.Count("DELETE", s => s.Contains("Name", StringComparison.OrdinalIgnoreCase)).Should().Be(0);

        await using var verify = CreateContext();
        (await verify.TestAuditables.Select(e => e.Id).ToListAsync()).Should().Equal(keptId);
        var audited = await verify.Set<MutationAuditLogEntity>().Where(l => l.Action == "delete")
            .Select(l => l.EntityId).ToListAsync();
        audited.Should().HaveCount(total).And.NotContain(keptId);
    }

    [Fact]
    public async Task AuditedExecuteDelete_QueryIncludingSoftDeletedRows_DeletesThem()
    {
        var id = await SeedAsync();
        await using (var seed = CreateContext())
        {
            await seed.AuditedSoftDeleteAsync(seed.TestAuditables.Where(e => e.Id == id), User(), Scope);
        }

        await using var context = CreateContext();
        var deleted = await context.AuditedExecuteDeleteAsync(
            context.TestAuditables.IncludingDeleted().Where(e => e.Id == id),
            User());

        deleted.Should().Be(1);

        await using var verify = CreateContext();
        (await verify.TestAuditables.IncludingDeleted().AnyAsync(e => e.Id == id)).Should().BeFalse();
    }

    [Fact]
    public async Task AuditedSoftDeleteWithEntities_RecordsARedactedPropertyAsRedacted()
    {
        await using (var seed = CreateContext())
        {
            seed.TestAuditables.Add(new TestAuditableEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenantId, Name = "SweepMe", SecretField = "top-secret",
            });
            await seed.SaveChangesAsync();
        }

        await using var context = CreateContext();
        await context.AuditedSoftDeleteWithEntitiesAsync(
            context.TestAuditables.Where(e => e.Name == "SweepMe"), User(), Scope);

        await using var verify = CreateContext();
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            (await verify.Set<MutationAuditLogEntity>().SingleAsync(l => l.Action == "delete")).ChangesJson!)!;
        snapshot["SecretField"].GetString().Should().Be("[redacted]");
        snapshot["Name"].GetString().Should().Be("SweepMe");
        snapshot.Should().NotContainKey("SysCreatedAt");
    }

    [Fact]
    public async Task AuditedExecuteDelete_RecordsAStoredValueItsConverterCouldNotReadAsUnreadable()
    {
        var ruleId = Guid.CreateVersion7();
        await using (var seed = CreateContext())
        {
            seed.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId,
                TenantId = _tenantId,
                Name = "Legacy",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                Severity = AlertRuleSeverity.Warning,
            });
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync("UPDATE alert_rules SET severity = 'normal'");
        }

        await using var context = CreateContext();
        await context.AuditedExecuteDeleteAsync(
            context.AlertRules.Where(r => r.Id == ruleId), User());

        await using var verify = CreateContext();
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            (await verify.Set<MutationAuditLogEntity>().SingleAsync(l => l.Action == "delete")).ChangesJson!)!;
        snapshot["Severity"].GetString().Should().Be("[unreadable]");
        snapshot["Name"].GetString().Should().Be("Legacy");
    }
}
