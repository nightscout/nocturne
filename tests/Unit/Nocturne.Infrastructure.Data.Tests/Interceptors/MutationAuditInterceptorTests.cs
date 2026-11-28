using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Interceptors;

#region Test Entities

[Table("test_auditable")]
public class TestAuditableEntity : ITenantScoped, ISoftDeletable, IAuditable
{
    [Key] public Guid Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    public string? Name { get; set; }

    public int Value { get; set; }

    [AuditIgnored] public DateTime SysCreatedAt { get; set; }

    [AuditIgnored] public DateTime SysUpdatedAt { get; set; }

    [AuditRedacted] public string? SecretField { get; set; }

    [Column("deleted_at")] public DateTime? DeletedAt { get; set; }
}

/// <summary>
/// Entity that implements IAuditable but NOT ISoftDeletable.
/// Used to test entity type naming ("SensorGlucoseEntity" -> "SensorGlucose").
/// </summary>
[Table("test_sensor_glucose")]
public class TestSensorGlucoseEntity : ITenantScoped, IAuditable
{
    [Key] public Guid Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    public double GlucoseValue { get; set; }
}

[Table("test_non_auditable")]
public class TestNonAuditableEntity : ITenantScoped
{
    [Key] public Guid Id { get; set; }

    [Column("tenant_id")] public Guid TenantId { get; set; }

    public string? Name { get; set; }
}

#endregion

#region Test DbContext

public class TestNocturneDbContext : NocturneDbContext
{
    public TestNocturneDbContext(DbContextOptions<NocturneDbContext> options) : base(options) { }

    public DbSet<TestAuditableEntity> TestAuditables { get; set; }
    public DbSet<TestSensorGlucoseEntity> TestSensorGlucoses { get; set; }
    public DbSet<TestNonAuditableEntity> TestNonAuditables { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<TestAuditableEntity>(e => e.Property(x => x.DeletedAt).IsRequired(false));

        modelBuilder.Entity<TestSensorGlucoseEntity>(e => e.ClearQueryFilters());

        modelBuilder.Entity<TestNonAuditableEntity>(e => e.ClearQueryFilters());
    }

    private static readonly SqliteSchemaTemplate Schema = new(connection =>
        new TestNocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options));

    /// <summary>Gives <paramref name="connection"/> this context's schema, from <see cref="SqliteSchemaTemplate"/>.</summary>
    public static void CreateSchema(SqliteConnection connection) => Schema.CopyInto(connection);
}

#endregion

[Trait("Category", "Unit")]
public class MutationAuditInterceptorTests : IDisposable
{
    private readonly DbConnection _connection;
    private readonly DbContextOptions<NocturneDbContext> _contextOptions;
    private readonly DbContextOptions<NocturneDbContext> _interceptedOptions;
    private readonly MutationAuditInterceptor _interceptor;
    private readonly Guid _tenantId = Guid.CreateVersion7();

    public MutationAuditInterceptorTests()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        TestNocturneDbContext.CreateSchema(connection);
        _connection = connection;

        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.Setup(x => x.HttpContext).Returns((HttpContext)null!);

        _interceptor = new MutationAuditInterceptor();

        _contextOptions = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite(_connection)
            .EnableSensitiveDataLogging()
            .Options;

        _interceptedOptions = new DbContextOptionsBuilder<NocturneDbContext>(_contextOptions)
            .AddInterceptors(_interceptor)
            .Options;

        using var context = CreateContext();

        // Seed the tenant so FK constraints are satisfied
        context.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "test" });
        context.SaveChanges();
    }

    /// <summary>
    /// A save with no audit context at all is treated as an unattributed background save and is
    /// not audited, so tests that assert an audit row need an actor. Tests covering the
    /// system/unattributed paths pass their own context (or null) explicitly.
    /// </summary>
    private TestNocturneDbContext CreateContext() => CreateContext(DefaultAuditContext());

    /// <summary>A context whose saves run through the real interceptor pipeline.</summary>
    private TestNocturneDbContext CreateInterceptedContext() =>
        CreateContext(DefaultAuditContext(), _interceptedOptions);

    private static StubAuditContext DefaultAuditContext() => new()
    {
        SubjectId = Guid.CreateVersion7(),
        SubjectName = "tester",
        AuthType = "SessionCookie",
        Endpoint = "POST /api/v4/treatments"
    };

    private TestNocturneDbContext CreateContext(
        IAuditContext? auditContext, DbContextOptions<NocturneDbContext>? options = null)
    {
        var context = new TestNocturneDbContext(options ?? _contextOptions);
        context.TenantId = _tenantId;
        context.AttributedTo(auditContext);
        return context;
    }

    private sealed class StubAuditContext : IAuditContext
    {
        public Guid? SubjectId { get; init; }
        public string? SubjectName { get; init; }
        public string? AuthType { get; init; }
        public string? IpAddress { get; init; }
        public Guid? TokenId { get; init; }
        public string? TraceId { get; init; }
        public string? Endpoint { get; init; }
        public bool IsSystem { get; init; }
    }

    public void Dispose()
    {
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Create_ProducesAuditRecordWithCreateActionAndNullChanges()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "Test",
            Value = 42,
            SecretField = "secret"
        };

        context.TestAuditables.Add(entity);

        await InvokeSavingChanges(context);

        var auditLogs = context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var log = auditLogs[0];
        log.Action.Should().Be("create");
        log.ChangesJson.Should().BeNull();
        log.EntityType.Should().Be("TestAuditable");
        log.EntityId.Should().Be(entity.Id);
        log.TenantId.Should().Be(_tenantId);
        log.AuthType.Should().Be("SessionCookie");
        log.ActorName.Should().Be("tester");
        log.Endpoint.Should().Be("POST /api/v4/treatments");
    }

    [Fact]
    public async Task Update_ProducesAuditRecordWithChangedFieldDiff()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "Original",
            Value = 10
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        // Modify in a fresh context
        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.Name = "Updated";

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var log = auditLogs[0];
        log.Action.Should().Be("update");
        log.ChangesJson.Should().NotBeNull();

        var changes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
        changes.Should().ContainKey("Name");
        var nameChange = changes!["Name"];
        nameChange.GetProperty("old").GetString().Should().Be("Original");
        nameChange.GetProperty("new").GetString().Should().Be("Updated");
    }

    [Fact]
    public async Task Update_WithNoActualChanges_ProducesNoAuditRecord()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "Same",
            Value = 5
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        // Re-fetch and mark as modified without changing anything
        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        context2.Entry(tracked!).State = EntityState.Modified;

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task HardDelete_ProducesDeleteActionWithFullSnapshot()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "ToDelete",
            Value = 99,
            SecretField = "top-secret"
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        context2.TestAuditables.Remove(tracked!);

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var log = auditLogs[0];
        log.Action.Should().Be("delete");
        log.ChangesJson.Should().NotBeNull();

        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
        snapshot.Should().ContainKey("Name");
        snapshot.Should().ContainKey("Value");
        // Redacted field should show "[redacted]"
        snapshot.Should().ContainKey("SecretField");
        snapshot!["SecretField"].GetString().Should().Be("[redacted]");
        // Ignored fields should be absent
        snapshot.Should().NotContainKey("SysCreatedAt");
        snapshot.Should().NotContainKey("SysUpdatedAt");
    }

    [Fact]
    public async Task SoftDelete_DeletedAtNullToNonNull_ProducesDeleteActionWithFullSnapshot()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "SoftDeleteMe",
            Value = 7,
            DeletedAt = null
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.DeletedAt = DateTime.UtcNow;

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var log = auditLogs[0];
        log.Action.Should().Be("delete");
        log.ChangesJson.Should().NotBeNull();

        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
        // Snapshot uses OriginalValue, so it should have the pre-delete state
        snapshot.Should().ContainKey("Name");
    }

    [Fact]
    public async Task Restore_DeletedAtNonNullToNull_ProducesRestoreActionWithFullSnapshot()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "RestoreMe",
            Value = 3,
            DeletedAt = DateTime.UtcNow
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        // Bypass soft-delete filter to load the soft-deleted entity
        var tracked = await context2.TestAuditables.IgnoreQueryFilters().FirstAsync(e => e.Id == entity.Id);
        tracked.DeletedAt = null;

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var log = auditLogs[0];
        log.Action.Should().Be("restore");
        log.ChangesJson.Should().NotBeNull();

        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
        // Restore snapshot uses CurrentValue
        snapshot.Should().ContainKey("Name");
        snapshot!["Name"].GetString().Should().Be("RestoreMe");
    }

    [Fact]
    public async Task SoftDelete_UserAttributed_SetsDeletedByUserTrue()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "UserDeleteMe",
            DeletedAt = null
        };
        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var auditContext = new Mock<IAuditContext>();
        auditContext.Setup(x => x.AuthType).Returns("Bearer");
        context2.AttributedTo(auditContext.Object);

        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.DeletedAt = DateTime.UtcNow;

        await InvokeSavingChanges(context2);

        ((bool)context2.Entry(tracked).Property("DeletedByUser").CurrentValue!).Should().BeTrue();
    }

    [Fact]
    public async Task SoftDelete_OfSoftDeletableRowThatIsNotAudited_MaintainsDeletedByUser_ButProducesNoAuditRecord()
    {
        // Heart rates are soft-deletable but not audited; the dedup flag must still say who deleted.
        using var context = CreateContext();
        var userDeleted = new HeartRateEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, Timestamp = DateTime.UtcNow, Bpm = 70 };
        var systemDeleted = new HeartRateEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, Timestamp = DateTime.UtcNow, Bpm = 71 };
        context.HeartRates.AddRange(userDeleted, systemDeleted);
        await context.SaveChangesAsync();

        using var userContext = CreateContext();
        var trackedByUser = await userContext.HeartRates.FindAsync(_tenantId, userDeleted.Id);
        trackedByUser!.DeletedAt = DateTime.UtcNow;
        await InvokeSavingChanges(userContext);

        using var systemContext = CreateContext(new StubAuditContext { IsSystem = true });
        var trackedBySystem = await systemContext.HeartRates.FindAsync(_tenantId, systemDeleted.Id);
        trackedBySystem!.DeletedAt = DateTime.UtcNow;
        await InvokeSavingChanges(systemContext);

        ((bool)userContext.Entry(trackedByUser).Property("DeletedByUser").CurrentValue!).Should().BeTrue();
        ((bool)systemContext.Entry(trackedBySystem).Property("DeletedByUser").CurrentValue!).Should().BeFalse();
        userContext.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
    }

    [Fact]
    public async Task SoftDelete_NullAuditContext_MaintainsDeletedByUser_ButProducesNoAuditRecord()
    {
        // No AuditContext and null HttpContext: an unattributed background save. The audit row
        // would carry a null actor, auth type and endpoint, so it is skipped — but the dedup flag
        // maintenance still has to run or connector resync semantics change.
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "SystemDeleteMe",
            DeletedAt = null
        };
        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext(auditContext: null);
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.DeletedAt = DateTime.UtcNow;

        await InvokeSavingChanges(context2);

        ((bool)context2.Entry(tracked).Property("DeletedByUser").CurrentValue!).Should().BeFalse();
        context2.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
    }

    [Fact]
    public async Task Create_NullAuditContext_ProducesNoAuditRecord()
    {
        // Regression guard for the ~350k rows/week of all-null audit rows written by background
        // jobs (Nightscout migration/backfill) that never populate an audit context.
        using var context = CreateContext(auditContext: null);
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "BackgroundBackfill",
            Value = 1
        };

        context.TestAuditables.Add(entity);

        await InvokeSavingChanges(context);

        context.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
    }

    [Fact]
    public async Task ContextAuditContext_AttributesTheLog()
    {
        using var context = CreateContext(new StubAuditContext
        {
            AuthType = "SessionCookie",
            SubjectName = "clicker",
            Endpoint = "POST /api/v4/treatments"
        });
        context.TestAuditables.Add(new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "UserWrite"
        });

        await InvokeSavingChanges(context);

        var log = context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity).Single();
        log.AuthType.Should().Be("SessionCookie");
        log.ActorName.Should().Be("clicker");
    }

    [Fact]
    public async Task Restore_ResetsDeletedByUserToFalse()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "RestoreMe",
            DeletedAt = DateTime.UtcNow
        };
        context.TestAuditables.Add(entity);
        context.Entry(entity).Property("DeletedByUser").CurrentValue = true;
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.IgnoreQueryFilters().FirstAsync(e => e.Id == entity.Id);
        tracked.DeletedAt = null;

        await InvokeSavingChanges(context2);

        ((bool)context2.Entry(tracked).Property("DeletedByUser").CurrentValue!).Should().BeFalse();
    }

    [Fact]
    public async Task AuditIgnored_PropertiesOmittedFromUpdateDiffs()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "IgnoreTest",
            Value = 1,
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.SysUpdatedAt = DateTime.UtcNow.AddHours(1);
        tracked.Name = "Changed";

        await InvokeSavingChanges(context2);

        var auditLogs = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        var changes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(auditLogs[0].ChangesJson!);
        changes.Should().ContainKey("Name");
        changes.Should().NotContainKey("SysCreatedAt");
        changes.Should().NotContainKey("SysUpdatedAt");
    }

    [Fact]
    public async Task AuditIgnored_PropertiesOmittedFromDeleteSnapshot()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "IgnoreDeleteTest",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        context2.TestAuditables.Remove(tracked!);

        await InvokeSavingChanges(context2);

        var log = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity).Single();
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
        snapshot.Should().NotContainKey("SysCreatedAt");
        snapshot.Should().NotContainKey("SysUpdatedAt");
    }

    [Fact]
    public async Task AuditRedacted_ShowsRedactedInsteadOfActualValues()
    {
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "RedactTest",
            SecretField = "old-secret"
        };

        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.SecretField = "new-secret";

        await InvokeSavingChanges(context2);

        var log = context2.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity).Single();
        var changes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);

        changes.Should().ContainKey("SecretField");
        var secretChange = changes!["SecretField"];
        secretChange.GetProperty("old").GetString().Should().Be("[redacted]");
        secretChange.GetProperty("new").GetString().Should().Be("[redacted]");
    }

    [Fact]
    public async Task A_stored_value_its_converter_could_not_read_is_recorded_as_unreadable()
    {
        var ruleId = Guid.CreateVersion7();
        using (var context = CreateContext())
        {
            context.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId,
                TenantId = _tenantId,
                Name = "Legacy",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                Severity = AlertRuleSeverity.Warning,
            });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlRawAsync("UPDATE alert_rules SET severity = 'normal'");
        }

        using var editing = CreateContext();
        var rule = await editing.AlertRules.SingleAsync(r => r.Id == ruleId);
        rule.Severity = AlertRuleSeverity.Critical;
        await InvokeSavingChanges(editing);
        var update = editing.ChangeTracker.Entries<MutationAuditLogEntity>().Select(e => e.Entity).Single();

        using var deleting = CreateContext();
        deleting.AlertRules.Remove(await deleting.AlertRules.SingleAsync(r => r.Id == ruleId));
        await InvokeSavingChanges(deleting);
        var delete = deleting.ChangeTracker.Entries<MutationAuditLogEntity>().Select(e => e.Entity).Single();

        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(update.ChangesJson!)!["Severity"]
            .GetProperty("old").GetString().Should().Be("[unreadable]");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(delete.ChangesJson!)!["Severity"]
            .GetString().Should().Be("[unreadable]");
    }

    [Theory]
    [InlineData(nameof(SettingsEntity.Value))]
    [InlineData(nameof(SettingsEntity.AdditionalPropertiesJson))]
    public void Settings_values_are_redacted_since_settings_documents_carry_credentials(string property)
    {
        typeof(SettingsEntity).GetProperty(property)!
            .IsDefined(typeof(AuditRedactedAttribute), inherit: true).Should().BeTrue();
    }

    [Fact]
    public void A_saved_reports_spec_is_redacted_since_it_carries_the_builders_state()
    {
        typeof(ReportSpecEntity).GetProperty(nameof(ReportSpecEntity.Spec))!
            .IsDefined(typeof(AuditRedactedAttribute), inherit: true).Should().BeTrue();
        typeof(ReportSpecEntity).GetProperty(nameof(ReportSpecEntity.Name))!
            .IsDefined(typeof(AuditRedactedAttribute), inherit: true).Should().BeFalse("the name stays in the audit, as it was");
    }

    [Fact]
    public async Task EntityTypeNaming_RemovesEntitySuffix()
    {
        using var context = CreateContext();
        var entity = new TestSensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            GlucoseValue = 120.5
        };

        context.TestSensorGlucoses.Add(entity);

        await InvokeSavingChanges(context);

        var log = context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity).Single();
        log.EntityType.Should().Be("TestSensorGlucose");
    }

    [Fact]
    public async Task NonAuditableEntity_ProducesNoAuditRecord()
    {
        using var context = CreateContext();
        var entity = new TestNonAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "NotAudited"
        };

        context.TestNonAuditables.Add(entity);

        await InvokeSavingChanges(context);

        var auditLogs = context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task MutationAuditLogEntity_DoesNotTriggerRecursiveAuditing()
    {
        // MutationAuditLogEntity does not implement IAuditable, so adding one
        // directly should not produce any additional audit records.
        using var context = CreateContext();
        var auditLog = new MutationAuditLogEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            EntityType = "SomeEntity",
            EntityId = Guid.CreateVersion7(),
            Action = "create",
            CreatedAt = DateTime.UtcNow
        };

        context.Set<MutationAuditLogEntity>().Add(auditLog);

        await InvokeSavingChanges(context);

        // Only the one we manually added should exist -- no recursive audit
        var auditLogs = context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Select(e => e.Entity)
            .ToList();

        auditLogs.Should().HaveCount(1);
        auditLogs[0].Should().BeSameAs(auditLog);
    }

    [Fact]
    public async Task Create_UnderSystemAuditContext_ProducesNoAuditRecord()
    {
        // System/connector/background mutations carry IsSystem=true and are NOT audited —
        // their provenance lives on the records themselves. Regression guard for the
        // mutation_audit_log firehose (~1.8M actorless rows/day) that filled prod disk.
        using var context = CreateContext();
        context.AttributedTo(SystemAuditContext.ForService("service:demo-generator"));

        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "SystemTest",
            Value = 1
        };

        context.TestAuditables.Add(entity);

        await InvokeSavingChanges(context);

        context.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
    }

    [Fact]
    public async Task SoftDelete_UnderSystemAuditContext_MaintainsDeletedByUser_ButProducesNoAuditRecord()
    {
        // The dedup/soft-delete maintenance must still run for system mutations even though
        // no audit row is written, so connector resync semantics are unchanged.
        using var context = CreateContext();
        var entity = new TestAuditableEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "SystemDeleteMe",
            DeletedAt = null
        };
        context.TestAuditables.Add(entity);
        await context.SaveChangesAsync();

        using var context2 = CreateContext();
        context2.AttributedTo(SystemAuditContext.ForService("connector:dexcom"));
        var tracked = await context2.TestAuditables.FindAsync(entity.Id);
        tracked!.DeletedAt = DateTime.UtcNow;

        await InvokeSavingChanges(context2);

        context2.Entry(tracked).Property("DeletedByUser").CurrentValue.Should().NotBeNull();
        context2.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
    }

    [Fact]
    public async Task FailedSave_RetriedOnSameContext_WritesOneAuditRowPerChange()
    {
        var existing = new TestAuditableEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId };
        using (var seed = CreateContext())
        {
            seed.TestAuditables.Add(existing);
            await seed.SaveChangesAsync();
        }

        using var context = CreateInterceptedContext();
        var created = new TestAuditableEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, Name = "Kept" };
        var duplicate = new TestAuditableEntity { Id = existing.Id, TenantId = _tenantId, Name = "Clash" };
        context.TestAuditables.AddRange(created, duplicate);

        var failedSave = () => context.SaveChangesAsync();
        await failedSave.Should().ThrowAsync<DbUpdateException>();

        context.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();

        context.Entry(duplicate).State = EntityState.Detached;
        await context.SaveChangesAsync();

        using var verify = CreateContext();
        var rows = await verify.MutationAuditLog.ToListAsync();
        rows.Should().ContainSingle();
        rows[0].EntityId.Should().Be(created.Id);
        rows[0].Action.Should().Be("create");
    }

    [Fact]
    public async Task CancelledSave_LeavesNoAuditRowsTracked()
    {
        using var context = CreateInterceptedContext();
        var entity = new TestAuditableEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId };
        context.TestAuditables.Add(entity);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cancelledSave = () => context.SaveChangesAsync(cts.Token);
        await cancelledSave.Should().ThrowAsync<OperationCanceledException>();

        context.ChangeTracker.Entries<MutationAuditLogEntity>().Should().BeEmpty();
        context.Entry(entity).State.Should().Be(EntityState.Added);
    }

    [Fact]
    public async Task ConcurrencyFailedSave_LeavesNoAuditRowsTracked()
    {
        using var context = CreateInterceptedContext();
        var missing = new TestAuditableEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId };
        context.TestAuditables.Attach(missing).State = EntityState.Modified;
        var created = new TestAuditableEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId };
        context.TestAuditables.Add(created);

        var failedSave = () => context.SaveChangesAsync();
        await failedSave.Should().ThrowAsync<DbUpdateConcurrencyException>();

        context.ChangeTracker.Entries<MutationAuditLogEntity>()
            .Should().NotContain(e => e.State == EntityState.Added);
    }

    [Fact]
    public async Task A_clock_faces_config_change_is_recorded_leaf_by_leaf()
    {
        var faceId = await SeedClockFaceAsync(
            """{"rows":[{"elements":[{"type":"sg"}]}],"settings":{"showAlerts":false,"allowMarkSeen":false}}""");

        var changes = await UpdateClockFaceAsync(faceId,
            """{"rows":[{"elements":[{"type":"sg"},{"type":"time"}]}],"settings":{"showAlerts":true,"allowMarkSeen":false}}""");

        changes!.Keys.Should().BeEquivalentTo(
            "ConfigJson.settings.showAlerts", "ConfigJson.rows[0].elements[1].type");
        changes["ConfigJson.settings.showAlerts"].GetProperty("old").GetBoolean().Should().BeFalse();
        changes["ConfigJson.settings.showAlerts"].GetProperty("new").GetBoolean().Should().BeTrue();
        changes["ConfigJson.rows[0].elements[1].type"].GetProperty("old").ValueKind.Should().Be(JsonValueKind.Null);
        changes["ConfigJson.rows[0].elements[1].type"].GetProperty("new").GetString().Should().Be("time");
    }

    [Fact]
    public async Task A_clock_faces_config_rewritten_in_another_key_order_records_nothing()
    {
        var faceId = await SeedClockFaceAsync("""{"settings":{"showAlerts":true,"allowMarkSeen":false}}""");

        var changes = await UpdateClockFaceAsync(faceId, """{"settings":{"allowMarkSeen":false,"showAlerts":true}}""");

        changes.Should().BeNull();
    }

    [Fact]
    public async Task A_long_string_in_a_clock_faces_config_is_recorded_by_its_length_and_a_change_inside_it_is_kept()
    {
        var before = "data:" + new string('a', 300);
        var after = "data:" + new string('a', 299) + "b";
        var faceId = await SeedClockFaceAsync($$$"""{"settings":{"backgroundImage":"{{{before}}}"}}""");

        var changes = await UpdateClockFaceAsync(faceId, $$$"""{"settings":{"backgroundImage":"{{{after}}}"}}""");

        var change = changes!["ConfigJson.settings.backgroundImage"];
        change.GetProperty("old").GetString().Should().Be("[305 characters]");
        change.GetProperty("new").GetString().Should().Be("[305 characters]");
    }

    [Fact]
    public async Task A_clock_faces_config_that_is_not_json_is_recorded_as_the_string_it_is()
    {
        var faceId = await SeedClockFaceAsync("not json");

        var changes = await UpdateClockFaceAsync(faceId, """{"settings":{"showAlerts":true}}""");

        changes!["ConfigJson"].GetProperty("old").GetString().Should().Be("not json");
        changes["ConfigJson"].GetProperty("new").ValueKind.Should().Be(JsonValueKind.Null);
        changes["ConfigJson.settings.showAlerts"].GetProperty("new").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_deleted_clock_faces_snapshot_holds_its_config_with_long_strings_shortened()
    {
        var faceId = await SeedClockFaceAsync(
            $$$"""{"rows":[{"elements":[{"type":"sg"}]}],"settings":{"showAlerts":true,"backgroundImage":"{{{new string('x', 400)}}}"}}""");

        using var context = CreateContext();
        context.ClockFaces.Remove(await context.ClockFaces.SingleAsync(f => f.Id == faceId));
        await InvokeSavingChanges(context);

        var log = context.ChangeTracker.Entries<MutationAuditLogEntity>().Select(e => e.Entity).Single();
        log.Action.Should().Be("delete");
        log.EntityType.Should().Be("ClockFace");
        var snapshot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!)!;
        snapshot["Name"].GetString().Should().Be("Bedside");
        snapshot.Should().NotContainKeys(
            nameof(ClockFaceEntity.UpdatedAt), nameof(ClockFaceEntity.SysCreatedAt), nameof(ClockFaceEntity.SysUpdatedAt));
        var config = JsonDocument.Parse(snapshot["ConfigJson"].GetString()!).RootElement;
        config.GetProperty("rows")[0].GetProperty("elements")[0].GetProperty("type").GetString().Should().Be("sg");
        var settings = config.GetProperty("settings");
        settings.GetProperty("showAlerts").GetBoolean().Should().BeTrue();
        settings.GetProperty("backgroundImage").GetString().Should().Be("[400 characters]");
    }

    private async Task<Guid> SeedClockFaceAsync(string config)
    {
        using var context = CreateContext();
        var face = new ClockFaceEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, Name = "Bedside", ConfigJson = config };
        context.ClockFaces.Add(face);
        await context.SaveChangesAsync();
        return face.Id;
    }

    /// <summary>The changes of the update audit row for setting the face's config, or null when none is written.</summary>
    private async Task<Dictionary<string, JsonElement>?> UpdateClockFaceAsync(Guid faceId, string config)
    {
        using var context = CreateContext();
        var face = await context.ClockFaces.SingleAsync(f => f.Id == faceId);
        face.ConfigJson = config;
        face.UpdatedAt = DateTime.UtcNow.AddMinutes(1);
        await InvokeSavingChanges(context);

        var log = context.ChangeTracker.Entries<MutationAuditLogEntity>().Select(e => e.Entity).SingleOrDefault();
        return log is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.ChangesJson!);
    }

    /// <summary>
    /// Invokes the interceptor's SavingChangesAsync in the same way EF Core would,
    /// without actually saving to the database (we only need to inspect the ChangeTracker).
    /// </summary>
    private Task InvokeSavingChanges(DbContext context) => InvokeSavingChanges(context, _interceptor);

    private static async Task InvokeSavingChanges(DbContext context, MutationAuditInterceptor interceptor)
    {
        context.ChangeTracker.DetectChanges();

        var eventDefinition = new EventDefinition<string>(
            new Mock<ILoggingOptions>().Object,
            new EventId(1),
            LogLevel.Debug,
            "MutationAuditInterceptorTests",
            (LogLevel level) => (ILogger logger, string arg, Exception? ex) => { });

        var eventData = new DbContextEventData(
            eventDefinition,
            (def, data) => "test",
            context);

        await interceptor.SavingChangesAsync(eventData, default);
    }
}
