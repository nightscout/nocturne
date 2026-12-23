using System.Text.Json;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Covers the legacy delete paths through <see cref="TreatmentDecomposer"/> — the v1 bulk delete
/// (<c>DELETE /api/v1/treatments?find[created_at][…]</c>) and the v1/v3 single-treatment delete: every
/// record either removes must be soft-deleted through the audited path so the delete is attributed and
/// <see cref="SoftDeleteDedupExtensions"/> stops a connector resync re-creating what the user removed.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerDeleteTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string AuthType = "SessionCookie";

    /// <summary>Every seeded record sits inside this window; the find query below brackets it.</summary>
    private static readonly DateTime Inside = new(2023, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Outside = new(2024, 6, 1, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The legacy treatment id every decomposed row shares on the single-delete path.</summary>
    private const string LegacyTreatmentId = "treat-1";

    private const string Find =
        "find[created_at][$gte]=2023-01-01T00:00:00.000Z&find[created_at][$lte]=2023-01-02T00:00:00.000Z";

    private readonly SqliteTestDatabase _db;
    private readonly RecordingLegacyReads _legacyReads = new();
    private readonly RecordingRecordChangeSubscriber _published = new();

    /// <summary>Every table a legacy treatment decomposes into, which a delete here sweeps around the repositories.</summary>
    private static readonly Type[] DecomposedModels =
    [
        typeof(Nocturne.Core.Models.V4.Bolus), typeof(Nocturne.Core.Models.V4.TempBasal),
        typeof(Nocturne.Core.Models.V4.CarbIntake), typeof(Nocturne.Core.Models.V4.BGCheck),
        typeof(Nocturne.Core.Models.V4.Note), typeof(Nocturne.Core.Models.V4.DeviceEvent),
        typeof(Nocturne.Core.Models.V4.BolusCalculation), typeof(Nocturne.Core.Models.V4.ProfileActivation),
    ];

    private readonly AuditContext _userAuditContext = new()
    {
        SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        SubjectName = "owner@example.com",
        AuthType = AuthType,
        Endpoint = "DELETE /api/v1/treatments"
    };

    public TreatmentDecomposerDeleteTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private NocturneDbContext NewContext() => _db.CreateContext(TenantId);

    private TreatmentDecomposer CreateDecomposer(
        NocturneDbContext context,
        IAuditContext auditContext,
        Microsoft.Extensions.Logging.ILogger<TreatmentDecomposer>? logger = null) => TreatmentDecomposerDoubles.Build(
        context.AsFactory(),
        audit: auditContext,
        logger: logger,
        changes: _legacyReads.AsRecordChanges(_published));

    /// <summary>One record of every type the sweep covers, plus a bolus outside the window.</summary>
    /// <param name="legacyIdFor">
    /// Maps a record type to the legacy id it is seeded with, so the by-time sweep can seed distinct
    /// ids while the by-legacy-id delete seeds one treatment's worth of correlated rows.
    /// </param>
    private void SeedOneOfEachType(Func<string, string>? legacyIdFor = null)
    {
        legacyIdFor ??= type => $"{type}-1";

        using var db = NewContext();

        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("bolus"),
            Timestamp = Inside,
            Insulin = 1.5
        });
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "bolus-outside",
            Timestamp = Outside,
            Insulin = 2.5
        });
        db.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("carb"),
            Timestamp = Inside,
            Carbs = 20
        });
        db.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("bgcheck"),
            Timestamp = Inside,
            Glucose = 100
        });
        db.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("note"),
            Timestamp = Inside,
            Text = "hello"
        });
        db.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("devevent"),
            Timestamp = Inside,
            EventType = "Site Change"
        });
        db.BolusCalculations.Add(new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("boluscalc"),
            Timestamp = Inside
        });
        db.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyIdFor("tempbasal"),
            Timestamp = Inside,
            Rate = 0.8,
            Origin = "Algorithm"
        });

        db.SaveChanges();
    }

    private async Task<long> BulkDeleteAsync(IAuditContext auditContext)
    {
        await using var ctx = NewContext();
        return await CreateDecomposer(ctx, auditContext).BulkDeleteAsync(Find, WriteOrigin.Live);
    }

    [Fact]
    public async Task BulkDelete_UserContext_BlocksConnectorResyncFromRecreatingEveryType()
    {
        SeedOneOfEachType();

        (await BulkDeleteAsync(_userAuditContext)).Should().Be(7);

        await using var assertCtx = NewContext();

        (await assertCtx.GetBlockingLegacyIdsAsync<BolusEntity>(["bolus-1"])).Held.Should().Contain("bolus-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<CarbIntakeEntity>(["carb-1"])).Held.Should().Contain("carb-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<BGCheckEntity>(["bgcheck-1"])).Held.Should().Contain("bgcheck-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<NoteEntity>(["note-1"])).Held.Should().Contain("note-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<DeviceEventEntity>(["devevent-1"])).Held.Should().Contain("devevent-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<BolusCalculationEntity>(["boluscalc-1"])).Held.Should().Contain("boluscalc-1");
        (await assertCtx.GetBlockingLegacyIdsAsync<TempBasalEntity>(["tempbasal-1"])).Held.Should().Contain("tempbasal-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("token=x")]
    [InlineData("count=5&token=x")]
    [InlineData("{\"created_at\":")]
    public async Task BulkDelete_WithAFindThatHasNoConditions_DeletesNothing(string? find)
    {
        SeedOneOfEachType();

        await using (var ctx = NewContext())
            (await CreateDecomposer(ctx, _userAuditContext).BulkDeleteAsync(find, WriteOrigin.Live)).Should().Be(0);

        await using var assertCtx = NewContext();
        (await assertCtx.Boluses.IgnoreQueryFilters().Where(b => b.DeletedAt != null).CountAsync()).Should().Be(0);
        (await assertCtx.Notes.IgnoreQueryFilters().Where(n => n.DeletedAt != null).CountAsync()).Should().Be(0);
        (await assertCtx.CarbIntakes.IgnoreQueryFilters().Where(c => c.DeletedAt != null).CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("find[created_at][$gte]=-99999999999999")]
    [InlineData("find[created_at][$gte]=99999999999999999")]
    public async Task BulkDelete_WhenTheOnlyBoundIsOutOfRange_DeletesNothing(string find)
    {
        SeedOneOfEachType();

        await using (var ctx = NewContext())
            (await CreateDecomposer(ctx, _userAuditContext).BulkDeleteAsync(find, WriteOrigin.Live)).Should().Be(0);

        await using var assertCtx = NewContext();
        (await assertCtx.Boluses.IgnoreQueryFilters().Where(b => b.DeletedAt != null).CountAsync()).Should().Be(0);
        (await assertCtx.Notes.IgnoreQueryFilters().Where(n => n.DeletedAt != null).CountAsync()).Should().Be(0);
        (await assertCtx.CarbIntakes.IgnoreQueryFilters().Where(c => c.DeletedAt != null).CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("find[]=")]
    [InlineData("{\"$and\":[]}")]
    [InlineData("{\"created_at\":{}}")]
    [InlineData("{}")]
    public async Task BulkDelete_WhenTheFindHasNoConditions_RefusesAtTheEmptyGuard(string find)
    {
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<TreatmentDecomposer>>();

        await using var ctx = NewContext();
        (await CreateDecomposer(ctx, _userAuditContext, logger: logger.Object).BulkDeleteAsync(find, WriteOrigin.Live)).Should().Be(0);

        logger.Invocations
            .Where(i => i.Method.Name == nameof(Microsoft.Extensions.Logging.ILogger.Log))
            .Select(i => i.Arguments[2]!.ToString())
            .Should().Contain(m => m!.Contains("has no conditions"));
    }

    [Fact]
    public async Task BulkDelete_NeverLogsTheRawFind()
    {
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<TreatmentDecomposer>>();
        SeedOneOfEachType();

        foreach (var find in new[] { Find + "&token=secret-value", "token=secret-value", "find[eventType]=Note&token=secret-value" })
        {
            await using var ctx = NewContext();
            await CreateDecomposer(ctx, _userAuditContext, logger: logger.Object).BulkDeleteAsync(find, WriteOrigin.Live);
        }

        logger.Invocations
            .Where(i => i.Method.Name == nameof(Microsoft.Extensions.Logging.ILogger.Log))
            .Select(i => i.Arguments[2]!.ToString())
            .Should().NotBeEmpty()
            .And.NotContain(m => m!.Contains("secret-value"));
    }

    [Fact]
    public async Task BulkDelete_UserContext_LeavesRecordsOutsideTheWindowUntouched()
    {
        SeedOneOfEachType();

        await BulkDeleteAsync(_userAuditContext);

        await using var assertCtx = NewContext();
        var outside = await assertCtx.Boluses.IgnoreQueryFilters()
            .SingleAsync(b => b.LegacyId == "bolus-outside");
        outside.DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task BulkDelete_UserContext_WritesOneSummaryRowPerTypeScopedToTheWindow()
    {
        SeedOneOfEachType();

        await BulkDeleteAsync(_userAuditContext);

        await using var assertCtx = NewContext();
        var summaries = await assertCtx.MutationAuditLog.Where(a => a.Action == "bulk_delete").ToListAsync();

        summaries.Select(s => s.EntityType).Should().BeEquivalentTo(
            new[] { "Bolus", "CarbIntake", "BGCheck", "Note", "DeviceEvent", "BolusCalculation", "TempBasal" });
        summaries.Should().OnlyContain(s => s.EntityId == null && s.AuthType == AuthType);
        summaries.Should().OnlyContain(s => s.ChangesJson!.Contains(
            "timestamp=2023-01-01T00:00:00.0000000Z..2023-01-02T00:00:00.0000000Z"));
    }

    [Fact]
    public async Task BulkDelete_SystemContext_LeavesRecordsRecreatableAndRecordsOneSystemSummaryPerType()
    {
        SeedOneOfEachType();

        (await BulkDeleteAsync(SystemAuditContext.ForService("connector:nightscout"))).Should().Be(7);

        await using var assertCtx = NewContext();
        var bolus = await assertCtx.Boluses.IgnoreQueryFilters().SingleAsync(b => b.LegacyId == "bolus-1");
        bolus.DeletedAt.Should().NotBeNull();

        (await assertCtx.GetBlockingLegacyIdsAsync<BolusEntity>(["bolus-1"])).Held.Should().BeEmpty();
        (await assertCtx.GetBlockingLegacyIdsAsync<TempBasalEntity>(["tempbasal-1"])).Held.Should().BeEmpty();
        await ShouldRecordOneSystemSummaryPerTypeAsync(
            assertCtx, "timestamp=2023-01-01T00:00:00.0000000Z..2023-01-02T00:00:00.0000000Z");
    }

    private void SeedStateSpan(string originalId, string category, string source, string? metadataJson, DateTime start)
    {
        using var db = NewContext();
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = originalId,
            Category = category,
            State = "Active",
            StartTimestamp = start,
            Source = source,
            MetadataJson = metadataJson,
        });
        db.SaveChanges();
    }

    private void SeedActivation(
        string? legacyId, string? dataSource, DateTime start, string? syncIdentifier = null,
        string phase = nameof(Nocturne.Core.Models.V4.ProfileActivationPhase.Requested))
    {
        using var db = NewContext();
        db.ProfileActivations.Add(new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            SyncIdentifier = syncIdentifier,
            DataSource = dataSource,
            Timestamp = start,
            Phase = phase,
            Origin = nameof(Nocturne.Core.Models.V4.ProfileActivationOrigin.Uploader),
            BaseProfileName = "Weekend",
        });
        db.SaveChanges();
    }

    private static Treatment ProfileSwitch(string id, DateTime at, string profile, double? minutes = null) => new()
    {
        Id = id,
        EventType = "Profile Switch",
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        EnteredBy = "careportal",
        Profile = profile,
        DurationOnWire = minutes,
    };

    private async Task<ProfileActivationEntity> ActivationAsync(string legacyId)
    {
        await using var db = NewContext();
        return await db.ProfileActivations.AsNoTracking().IgnoreQueryFilters().SingleAsync(a => a.LegacyId == legacyId);
    }

    [Fact]
    public async Task DeletingTheNewestPermanentSwitchResumesThePreviousOne()
    {
        await using (var ctx = NewContext())
        {
            var decomposer = CreateDecomposer(ctx, _userAuditContext);
            await decomposer.DecomposeOneAsync(ProfileSwitch("weekday", Inside, "Weekday"), WriteOrigin.Live);
            await decomposer.DecomposeOneAsync(ProfileSwitch("weekend", Inside.AddHours(1), "Weekend"), WriteOrigin.Live);
        }
        (await ActivationAsync("weekday")).EndTimestamp.Should().Be(Inside.AddHours(1));

        await using (var ctx = NewContext())
            await CreateDecomposer(ctx, _userAuditContext).DeleteByLegacyIdAsync("weekend", WriteOrigin.Live);

        (await ActivationAsync("weekday")).EndTimestamp.Should().BeNull("nothing supersedes it any more");
    }

    [Fact]
    public async Task DeletingASwitchThatCutATemporaryOneShortRestoresItsLength()
    {
        await using (var ctx = NewContext())
        {
            var decomposer = CreateDecomposer(ctx, _userAuditContext);
            await decomposer.DecomposeOneAsync(ProfileSwitch("sick", Inside, "Sick", minutes: 120), WriteOrigin.Live);
            await decomposer.DecomposeOneAsync(ProfileSwitch("exercise", Inside.AddHours(1), "Exercise", minutes: 30), WriteOrigin.Live);
        }
        (await ActivationAsync("sick")).EndTimestamp.Should().Be(Inside.AddHours(1));

        await using (var ctx = NewContext())
            await CreateDecomposer(ctx, _userAuditContext).DeleteByLegacyIdAsync("exercise", WriteOrigin.Live);

        (await ActivationAsync("sick")).EndTimestamp.Should().Be(Inside.AddHours(2));
    }

    [Fact]
    public async Task BulkDeletingTheNewestSwitchResumesThePreviousOne()
    {
        await using (var ctx = NewContext())
        {
            var decomposer = CreateDecomposer(ctx, _userAuditContext);
            await decomposer.DecomposeOneAsync(ProfileSwitch("weekday", Inside.AddDays(-1), "Weekday"), WriteOrigin.Live);
            await decomposer.DecomposeOneAsync(ProfileSwitch("weekend", Inside, "Weekend"), WriteOrigin.Live);
        }

        await BulkDeleteAsync(_userAuditContext);

        (await ActivationAsync("weekday")).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task BulkDelete_UserContext_TombstonesTheServedStateSpansInTheWindowOnly()
    {
        SeedOneOfEachType();
        SeedStateSpan("override-1", "Override", "loop", """{"collection":"treatments","utcOffset":0}""", Inside);
        SeedStateSpan("tt-1", "TemporaryTarget", "aaps", """{"utcOffset":0}""", Inside);
        SeedStateSpan("devicestatus-override", "Override", "loop", """{"collection":"devicestatus"}""", Inside);
        SeedActivation("ps-1", null, Inside);
        SeedActivation("ps-outside", null, Outside);
        SeedActivation(null, "glooko-connector", Inside, syncIdentifier: "glooko_profile_1",
            phase: nameof(Nocturne.Core.Models.V4.ProfileActivationPhase.Effective));

        var count = await BulkDeleteAsync(_userAuditContext);

        await using var assertCtx = NewContext();
        var deleted = await assertCtx.StateSpans.IgnoreQueryFilters()
            .Where(s => s.DeletedAt != null)
            .Select(s => new { s.LegacyId, ByUser = EF.Property<bool>(s, "DeletedByUser") })
            .ToListAsync();
        deleted.Select(s => s.LegacyId).Should().BeEquivalentTo(new[] { "override-1", "tt-1" });
        deleted.Should().OnlyContain(s => s.ByUser);
        var deletedActivations = await assertCtx.ProfileActivations.IgnoreQueryFilters()
            .Where(a => a.DeletedAt != null)
            .Select(a => new { a.LegacyId, ByUser = EF.Property<bool>(a, "DeletedByUser") })
            .ToListAsync();
        deletedActivations.Should().ContainSingle().Which.Should().Be(new { LegacyId = (string?)"ps-1", ByUser = true });
        count.Should().Be(10);
        (await assertCtx.MutationAuditLog.Where(a => a.Action == "bulk_delete" && a.EntityType == "StateSpan")
                .Select(a => a.ChangesJson).SingleAsync())
            .Should().Contain("\"count\":2");
    }

    private async Task<int> DeleteByLegacyIdAsync(IAuditContext auditContext)
    {
        await using var ctx = NewContext();
        return await CreateDecomposer(ctx, auditContext)
            .DeleteByLegacyIdAsync(LegacyTreatmentId, WriteOrigin.Live);
    }

    [Fact]
    public async Task DeleteFromSource_RemovesTheSourcesTreatmentSpansAndActivationsOnly()
    {
        SeedActivation("ps-1", "aaps", Inside);
        SeedStateSpan("override-1", "Override", "aaps", """{"collection":"treatments","utcOffset":0}""", Inside);
        SeedStateSpan("tt-1", "TemporaryTarget", "aaps", """{"utcOffset":0}""", Inside);
        SeedActivation("ps-2", "loop", Inside);
        SeedActivation("ps-unlisted", "aaps", Inside);
        SeedStateSpan("ds-override", "Override", "aaps", """{"reason":"devicestatus"}""", Inside);

        await using var ctx = NewContext();
        var deleted = await CreateDecomposer(ctx, SystemAuditContext.ForService("connector:aaps"))
            .DeleteFromSourceAsync("aaps", new HashSet<string> { "ps-1", "override-1", "tt-1", "ds-override" });

        deleted.Should().Be(3);
        await using var db = NewContext();
        var spans = await db.StateSpans.IgnoreQueryFilters().ToListAsync();
        spans.Where(s => s.DeletedAt != null).Select(s => s.LegacyId)
            .Should().BeEquivalentTo("override-1", "tt-1");
        (await db.ProfileActivations.IgnoreQueryFilters().Where(a => a.DeletedAt != null).Select(a => a.LegacyId).ToListAsync())
            .Should().Equal("ps-1");
        var audit = await db.MutationAuditLog.ToListAsync();
        audit.Select(a => a.EntityType).Should().BeEquivalentTo(["ProfileActivation", "StateSpan"]);
        audit.Should().OnlyContain(a => a.Action == "bulk_delete" && a.ActorSubjectId == null);
        foreach (var row in audit)
        {
            var scope = JsonDocument.Parse(row.ChangesJson!).RootElement.GetProperty("scope").GetString()!;
            scope.Should().StartWith("data_source=aaps;legacy_id=", "the summary names the source and the records it reconciled away");
            scope["data_source=aaps;legacy_id=".Length..].Split(',')
                .Should().BeEquivalentTo(["ps-1", "override-1", "tt-1", "ds-override"]);
        }
    }

    [Fact]
    public async Task DeleteByLegacyId_UserContext_BlocksConnectorResyncFromRecreatingEveryType()
    {
        SeedOneOfEachType(_ => LegacyTreatmentId);

        (await DeleteByLegacyIdAsync(_userAuditContext)).Should().Be(7);

        await using var assertCtx = NewContext();

        (await assertCtx.GetBlockingLegacyIdsAsync<BolusEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<CarbIntakeEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<BGCheckEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<NoteEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<DeviceEventEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<BolusCalculationEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
        (await assertCtx.GetBlockingLegacyIdsAsync<TempBasalEntity>([LegacyTreatmentId])).Held.Should().Contain(LegacyTreatmentId);
    }

    /// <summary>One row in every table a delete here sweeps, the served state spans included.</summary>
    private void SeedEveryTable()
    {
        SeedOneOfEachType();
        SeedActivation("activation-1", null, Inside);
        SeedStateSpan("span-1", "Override", "loop", """{"collection":"treatments","utcOffset":0}""", Inside);
    }

    private async Task<int> DeleteFromSourceAsync(params string[] legacyIds)
    {
        await using var ctx = NewContext();
        return await CreateDecomposer(ctx, SystemAuditContext.ForService("connector:aaps"))
            .DeleteFromSourceAsync("aaps", legacyIds.ToHashSet());
    }

    [Fact]
    public async Task BulkDelete_ClearsTheLegacyReadsOfEveryTableThatLostRows()
    {
        SeedEveryTable();

        await BulkDeleteAsync(_userAuditContext);

        _legacyReads.Models.Should().Contain([.. DecomposedModels, typeof(StateSpan)]);
    }

    [Fact]
    public async Task DeleteByLegacyId_ClearsTheLegacyReadsOfEveryTableThatLostRows()
    {
        SeedOneOfEachType(_ => LegacyTreatmentId);
        SeedActivation(LegacyTreatmentId, null, Inside);

        await DeleteByLegacyIdAsync(_userAuditContext);

        _legacyReads.Models.Should().Contain(DecomposedModels);
    }

    [Fact]
    public async Task DeleteFromSource_ClearsTheLegacyReadsOfEveryTableThatLostRows()
    {
        SeedActivation("ps-1", "aaps", Inside);
        SeedStateSpan("override-1", "Override", "aaps", """{"collection":"treatments","utcOffset":0}""", Inside);

        await DeleteFromSourceAsync("ps-1", "override-1");

        _legacyReads.Models.Should().Contain([typeof(Nocturne.Core.Models.V4.ProfileActivation), typeof(StateSpan)]);
    }

    /// <summary>
    /// The deletes around the repositories announce once, after the commit and type by type, the tables
    /// that lost rows, as a repository's write does, so the alert rules over a deleted site change are
    /// evaluated, a table that lost nothing moves no fact, and a v4 client is told of each row.
    /// </summary>
    [Fact]
    public async Task BulkDelete_AnnouncesEveryTableThatLostRowsOnceNamingItsRecords()
    {
        SeedEveryTable();

        await BulkDeleteAsync(_userAuditContext);

        _published.ShouldHaveAnnouncedDeletesOf([.. DecomposedModels, typeof(StateSpan)]);
    }

    [Fact]
    public async Task BulkDelete_OfAWindowWithOnlyABolusAnnouncesBolusOnly()
    {
        await using (var db = NewContext())
        {
            db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, LegacyId = "bolus-1", Timestamp = Inside, Insulin = 1 });
            await db.SaveChangesAsync();
        }

        await BulkDeleteAsync(_userAuditContext);

        _published.ShouldHaveAnnouncedDeletesOf(typeof(Nocturne.Core.Models.V4.Bolus));
    }

    /// <summary>
    /// A V1 delete of a bolus moves the insulin rules' facts and not glucose: before it named every
    /// table, its profile activation moved glucose with no reading, which evaluates at once, undebounced.
    /// </summary>
    [Fact]
    public async Task A_v1_delete_of_a_bolus_announces_bolus_only_and_moves_no_glucose()
    {
        SeedOneOfEachType(type => type == "bolus" ? LegacyTreatmentId : $"{type}-1");
        SeedActivation("activation-1", null, Inside);

        await DeleteByLegacyIdAsync(_userAuditContext);

        _published.ShouldHaveAnnouncedDeletesOf(typeof(Nocturne.Core.Models.V4.Bolus));
        var moved = Nocturne.API.Services.Alerts.ContextFactWrites.MovedIn(_published.Batches.Single());
        moved.Facts.Should().NotContain(Nocturne.API.Services.Alerts.ContextFactWrites.Glucose);
        moved.GlucoseWithoutReading.Should().BeFalse();
    }

    [Fact]
    public async Task A_v1_delete_of_a_site_change_announces_device_event_only()
    {
        SeedOneOfEachType(type => type == "devevent" ? LegacyTreatmentId : $"{type}-1");

        await DeleteByLegacyIdAsync(_userAuditContext);

        _published.ShouldHaveAnnouncedDeletesOf(typeof(Nocturne.Core.Models.V4.DeviceEvent));
    }

    [Fact]
    public async Task A_v1_delete_of_a_profile_switch_announces_profile_activation_only()
    {
        SeedOneOfEachType();
        SeedActivation(LegacyTreatmentId, null, Inside);

        await DeleteByLegacyIdAsync(_userAuditContext);

        _published.ShouldHaveAnnouncedDeletesOf(typeof(Nocturne.Core.Models.V4.ProfileActivation));
    }

    [Fact]
    public async Task DeleteFromSource_AnnouncesTheTablesThatLostRowsAndTheServedSpansOnceNamingTheirRecords()
    {
        SeedActivation("ps-1", "aaps", Inside);
        SeedStateSpan("override-1", "Override", "aaps", """{"collection":"treatments","utcOffset":0}""", Inside);

        await DeleteFromSourceAsync("ps-1", "override-1");

        _published.ShouldHaveAnnouncedDeletesOf(typeof(Nocturne.Core.Models.V4.ProfileActivation), typeof(StateSpan));
    }

    /// <summary>A backfill tells no client of a record; the caches and the alert rules still hear of its tables.</summary>
    [Fact]
    public async Task A_backfills_delete_names_no_record()
    {
        SeedOneOfEachType(type => type == "bolus" ? LegacyTreatmentId : $"{type}-1");

        await using (var ctx = NewContext())
            await CreateDecomposer(ctx, _userAuditContext).DeleteByLegacyIdAsync(LegacyTreatmentId, WriteOrigin.Backfill);

        _published.ShouldHaveAnnouncedOnly(typeof(Nocturne.Core.Models.V4.Bolus));
    }

    [Fact]
    public async Task A_delete_that_matches_nothing_announces_nothing()
    {
        SeedEveryTable();

        (await DeleteByLegacyIdAsync(_userAuditContext)).Should().Be(0);
        (await DeleteFromSourceAsync("absent")).Should().Be(0);
        await using (var ctx = NewContext())
            (await CreateDecomposer(ctx, _userAuditContext).BulkDeleteAsync(
                "find[created_at][$gte]=2020-01-01T00:00:00.000Z&find[created_at][$lte]=2020-01-02T00:00:00.000Z",
                WriteOrigin.Live)).Should().Be(0);

        _published.Batches.Should().BeEmpty();
        _legacyReads.Models.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteByLegacyId_UserContext_LeavesOtherTreatmentsUntouched()
    {
        SeedOneOfEachType(_ => LegacyTreatmentId);

        await DeleteByLegacyIdAsync(_userAuditContext);

        await using var assertCtx = NewContext();
        var other = await assertCtx.Boluses.IgnoreQueryFilters()
            .SingleAsync(b => b.LegacyId == "bolus-outside");
        other.DeletedAt.Should().BeNull();
    }

    /// <summary>
    /// One treatment's fan-out is a handful of rows, not a set, so each gets its own <c>delete</c>
    /// audit row rather than the <c>bulk_delete</c> summary the by-time sweep writes.
    /// </summary>
    [Fact]
    public async Task DeleteByLegacyId_UserContext_AuditsEachDecomposedRecordIndividually()
    {
        SeedOneOfEachType(_ => LegacyTreatmentId);

        await DeleteByLegacyIdAsync(_userAuditContext);

        await using var assertCtx = NewContext();
        var entries = await assertCtx.MutationAuditLog.ToListAsync();

        entries.Should().OnlyContain(a => a.Action == "delete" && a.EntityId != null && a.AuthType == AuthType);
        entries.Select(a => a.EntityType).Should().BeEquivalentTo(
            new[] { "Bolus", "CarbIntake", "BGCheck", "Note", "DeviceEvent", "BolusCalculation", "TempBasal" });
    }

    [Fact]
    public async Task DeleteByLegacyId_SystemContext_LeavesRecordsRecreatableAndRecordsOneSystemSummaryPerType()
    {
        SeedOneOfEachType(_ => LegacyTreatmentId);

        (await DeleteByLegacyIdAsync(SystemAuditContext.ForService("connector:nightscout"))).Should().Be(7);

        await using var assertCtx = NewContext();
        var bolus = await assertCtx.Boluses.IgnoreQueryFilters()
            .SingleAsync(b => b.LegacyId == LegacyTreatmentId);
        bolus.DeletedAt.Should().NotBeNull();

        (await assertCtx.GetBlockingLegacyIdsAsync<BolusEntity>([LegacyTreatmentId])).Held.Should().BeEmpty();
        (await assertCtx.GetBlockingLegacyIdsAsync<TempBasalEntity>([LegacyTreatmentId])).Held.Should().BeEmpty();
        await ShouldRecordOneSystemSummaryPerTypeAsync(assertCtx, $"legacy_id={LegacyTreatmentId}");
    }

    /// <summary>
    /// A system delete writes no row per record, only each table's one <c>bulk_delete</c> summary under the
    /// system actor, naming <paramref name="scope"/>.
    /// </summary>
    private static async Task ShouldRecordOneSystemSummaryPerTypeAsync(NocturneDbContext assertCtx, string scope)
    {
        var entries = await assertCtx.MutationAuditLog.ToListAsync();
        entries.Should().OnlyContain(a => a.Action == "bulk_delete" && a.EntityId == null && a.ActorSubjectId == null
            && a.ActorName == null && a.ChangesJson!.Contains(scope) && a.ChangesJson.Contains("\"count\":1"));
        entries.Select(a => a.EntityType).Should().BeEquivalentTo(
            new[] { "Bolus", "CarbIntake", "BGCheck", "Note", "DeviceEvent", "BolusCalculation", "TempBasal" });
    }
}
