using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Nocturne.API.Controllers.V4.Audit;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Audit;

[Trait("Category", "Unit")]
public class AuditControllerTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly Mock<ITenantAuditConfigCache> _configCache = new();

    public AuditControllerTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);

        _tenantAccessor = SettableTenantAccessor.Resolved(TenantId);
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    private AuditController CreateController(
        IReadOnlySet<string>? scopes = null,
        Dictionary<string, string?>? settings = null,
        IAuditConfigStore? store = null)
    {
        var factoryMock = new Mock<IDbContextFactory<NocturneDbContext>>();
        factoryMock
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _db.CreateContext());
        var contexts = factoryMock.Object.AsNocturneFactory();

        // No config keys set → SoftDeleteRetentionPolicy falls back to its 30-day default and
        // AuditRetentionPolicy to its 90-day default.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? [])
            .Build();

        var controller = new AuditController(
            new AuditLogReader(contexts),
            store ?? new AuditConfigRepository(contexts, time: TimeProvider.System),
            _tenantAccessor,
            _configCache.Object,
            configuration);

        var httpContext = new DefaultHttpContext();
        if (scopes != null)
            httpContext.Items["GrantedScopes"] = scopes;

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static IReadOnlySet<string> Scopes(params string[] permissions)
        => new HashSet<string>(permissions);

    private static IActionResult? Gate(string action, IReadOnlySet<string> scopes) =>
        ActionGate.Evaluate(typeof(AuditController), action, scopes, new AuthContext { IsAuthenticated = true });

    // ── Permission tests ────────────────────────────────────────────

    [Fact]
    public void GetMutations_WithoutAuditRead_Returns403()
    {
        Gate(nameof(AuditController.GetMutationAuditLog), Scopes("glucose.read"))
            .ShouldBeScopeRefusal(Scope.AuditRead);
    }

    [Fact]
    public async Task GetMutations_WithAuditRead_Returns200()
    {
        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetMutationAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task GetMutations_WithAuditManage_Returns200()
    {
        // audit.manage implies audit.read
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.GetMutationAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void GetMutations_WithNoScopes_Returns403()
    {
        Gate(nameof(AuditController.GetMutationAuditLog), Scopes())
            .ShouldBeScopeRefusal(Scope.AuditRead);
    }

    [Fact]
    public void GetReads_WithoutPermission_Returns403()
    {
        Gate(nameof(AuditController.GetReadAccessAuditLog), Scopes("glucose.read"))
            .ShouldBeScopeRefusal(Scope.AuditRead);
    }

    [Fact]
    public async Task GetReads_WithAuditRead_Returns200()
    {
        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetReadAccessAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void GetConfig_WithoutAuditRead_Returns403()
    {
        Gate(nameof(AuditController.GetAuditConfig), Scopes("glucose.read"))
            .ShouldBeScopeRefusal(Scope.AuditRead);
    }

    [Fact]
    public async Task GetConfig_WithAuditRead_Returns200()
    {
        _configCache
            .Setup(c => c.GetConfigAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAuditConfig(true, 90, 365));

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetAuditConfig(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void UpdateConfig_WithoutAuditManage_Returns403()
    {
        Gate(nameof(AuditController.UpdateAuditConfig), Scopes(Scope.AuditRead))
            .ShouldBeScopeRefusal(Scope.AuditManage);
    }

    [Fact]
    public async Task UpdateConfig_WithAuditManage_Returns200()
    {
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            ReadAuditRetentionDays = 90,
            MutationAuditRetentionDays = 365,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task UpdateConfig_WithSuperuser_Returns200()
    {
        var controller = CreateController(Scopes(Scope.FullAccess));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = false,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    /// <summary>
    /// A null mutation retention is the platform default (90 days), not infinity, so it does not
    /// automatically clear a longer soft-delete window. The tenant did not choose the failing
    /// value, so the floor is stored rather than the save refused — otherwise they could not
    /// change any other audit setting.
    /// </summary>
    [Fact]
    public async Task UpdateConfig_NullMutationRetentionBelowSoftDeleteWindow_StoresTheFloor()
    {
        var controller = CreateController(
            Scopes(Scope.AuditManage),
            new Dictionary<string, string?>
            {
                ["DataRetention:SoftDeleteRetentionDays"] = "180",
            });

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = null,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AuditConfigDto>()
            .Which.MutationAuditRetentionDays.Should().Be(180);
    }

    /// <summary>
    /// A value the tenant chose explicitly is still refused rather than silently raised.
    /// </summary>
    [Fact]
    public async Task UpdateConfig_ExplicitMutationRetentionBelowSoftDeleteWindow_Returns400()
    {
        var controller = CreateController(
            Scopes(Scope.AuditManage),
            new Dictionary<string, string?>
            {
                ["DataRetention:SoftDeleteRetentionDays"] = "180",
            });

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 90,
        }, CancellationToken.None);

        result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task UpdateConfig_NullMutationRetentionCoveringSoftDeleteWindow_Returns200()
    {
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = null,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    /// <summary>
    /// A zero or negative retention window puts the purge cutoff at or after now, which would
    /// delete access records for reads that just happened. Model validation rejects it before the
    /// action runs, so the bound lives on the DTO rather than in the action body.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-3650)]
    public void AuditConfigDto_RejectsANonPositiveRetentionWindow(int days)
    {
        ValidationErrorsFor(new AuditConfigDto { ReadAuditRetentionDays = days })
            .Should().Contain(m => m.Contains(nameof(AuditConfigDto.ReadAuditRetentionDays)));

        ValidationErrorsFor(new AuditConfigDto { MutationAuditRetentionDays = days })
            .Should().Contain(m => m.Contains(nameof(AuditConfigDto.MutationAuditRetentionDays)));
    }

    [Fact]
    public void AuditConfigDto_AcceptsNullAndPositiveRetentionWindows()
    {
        ValidationErrorsFor(new AuditConfigDto()).Should().BeEmpty();

        ValidationErrorsFor(new AuditConfigDto
        {
            ReadAuditRetentionDays = 1,
            MutationAuditRetentionDays = 3650,
        }).Should().BeEmpty();
    }

    private static List<string> ValidationErrorsFor(AuditConfigDto dto)
    {
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            dto,
            new System.ComponentModel.DataAnnotations.ValidationContext(dto),
            results,
            validateAllProperties: true);
        return [.. results.SelectMany(r => r.MemberNames)];
    }

    // ── Query tests ─────────────────────────────────────────────────

    [Fact]
    public async Task GetMutations_ReturnsPaginatedResponse()
    {
        // Seed some mutation log entries
        await using (var db = _db.CreateContext())
        {
            var now = DateTime.UtcNow;
            for (var i = 0; i < 5; i++)
            {
                db.MutationAuditLog.Add(new MutationAuditLogEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    EntityType = "Entry",
                    EntityId = Guid.CreateVersion7(),
                    Action = "create",
                    CreatedAt = now.AddMinutes(-i),
                });
            }
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetMutationAuditLog(
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, limit: 3);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<PaginatedResponse<MutationAuditDto>>().Subject;
        response.Data.Should().HaveCount(3);
        response.Pagination.Total.Should().Be(5);
        response.Pagination.Limit.Should().Be(3);
    }

    [Fact]
    public async Task GetMutations_FiltersByDateRange()
    {
        var now = DateTime.UtcNow;
        await using (var db = _db.CreateContext())
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                EntityType = "Entry",
                EntityId = Guid.CreateVersion7(),
                Action = "create",
                CreatedAt = now.AddDays(-10), // outside range
            });
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                EntityType = "Treatment",
                EntityId = Guid.CreateVersion7(),
                Action = "update",
                CreatedAt = now.AddHours(-1), // inside range
            });
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetMutationAuditLog(
            now.AddDays(-1), now);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<PaginatedResponse<MutationAuditDto>>().Subject;
        response.Data.Should().HaveCount(1);
        response.Data.First().EntityType.Should().Be("Treatment");
    }

    [Fact]
    public async Task GetReads_ReturnsPaginatedResponse()
    {
        await using (var db = _db.CreateContext())
        {
            var now = DateTime.UtcNow;
            for (var i = 0; i < 3; i++)
            {
                db.ReadAccessLog.Add(new ReadAccessLogEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    Endpoint = $"GET /api/v4/sensor-glucoses",
                    StatusCode = 200,
                    CreatedAt = now.AddMinutes(-i),
                });
            }
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetReadAccessAuditLog(
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<PaginatedResponse<ReadAccessAuditDto>>().Subject;
        response.Data.Should().HaveCount(3);
        response.Pagination.Total.Should().Be(3);
    }

    [Fact]
    public async Task GetMutations_CarriesEveryColumnIntoItsOwnDtoField()
    {
        var actor = Guid.CreateVersion7();
        var entityId = Guid.CreateVersion7();
        var created = DateTime.UtcNow.AddMinutes(-5);
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = id, TenantId = TenantId, EntityType = "Bolus", EntityId = entityId, Action = "update",
                ChangesJson = "{\"units\":2}", ActorSubjectId = actor, ActorName = "Ada", AuthType = "oauth",
                IpAddress = "10.0.0.1", Endpoint = "/api/v4/boluses", CreatedAt = created,
            });
            await db.SaveChangesAsync();
        }

        var result = await CreateController(Scopes(Scope.AuditRead)).GetMutationAuditLog(
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        var dto = ((PaginatedResponse<MutationAuditDto>)result.Should().BeOfType<OkObjectResult>().Subject.Value!).Data.Single();
        dto.Should().BeEquivalentTo(new MutationAuditDto
        {
            Id = id, CreatedAt = created, EntityType = "Bolus", EntityId = entityId, Action = "update",
            Changes = "{\"units\":2}", ActorSubjectId = actor, ActorName = "Ada", AuthType = "oauth",
            IpAddress = "10.0.0.1", Endpoint = "/api/v4/boluses",
        });
    }

    [Fact]
    public async Task GetReads_CarriesEveryColumnIntoItsOwnDtoField()
    {
        var actor = Guid.CreateVersion7();
        var created = DateTime.UtcNow.AddMinutes(-5);
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.ReadAccessLog.Add(new ReadAccessLogEntity
            {
                Id = id, TenantId = TenantId, Endpoint = "GET /api/v4/boluses", EntityType = "Bolus", RecordCount = 17,
                StatusCode = 403, QueryParametersJson = "{\"q\":1}", ActorSubjectId = actor, ActorName = "Ada",
                AuthType = "oauth", IpAddress = "10.0.0.1", CredentialFingerprint = "fp-123", CreatedAt = created,
            });
            await db.SaveChangesAsync();
        }

        var result = await CreateController(Scopes(Scope.AuditRead)).GetReadAccessAuditLog(
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        var dto = ((PaginatedResponse<ReadAccessAuditDto>)result.Should().BeOfType<OkObjectResult>().Subject.Value!).Data.Single();
        dto.Should().BeEquivalentTo(new ReadAccessAuditDto
        {
            Id = id, CreatedAt = created, Endpoint = "GET /api/v4/boluses", EntityType = "Bolus", RecordCount = 17,
            StatusCode = 403, QueryParameters = "{\"q\":1}", ActorSubjectId = actor, ActorName = "Ada",
            AuthType = "oauth", IpAddress = "10.0.0.1", CredentialFingerprint = "fp-123",
        });
    }

    [Fact]
    public async Task GetMutations_FiltersByActorSubjectIdAndReturnsTheActor()
    {
        var actor = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await using (var db = _db.CreateContext())
        {
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                EntityType = "Entry",
                Action = "create",
                ActorSubjectId = actor,
                ActorName = "Alex",
                CreatedAt = now.AddMinutes(-1),
            });
            db.MutationAuditLog.Add(new MutationAuditLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                EntityType = "Entry",
                Action = "create",
                ActorSubjectId = Guid.CreateVersion7(),
                CreatedAt = now.AddMinutes(-2),
            });
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetMutationAuditLog(
            now.AddHours(-1), now, actorSubjectId: actor);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var row = ok.Value.Should().BeOfType<PaginatedResponse<MutationAuditDto>>().Subject
            .Data.Should().ContainSingle().Subject;
        row.ActorSubjectId.Should().Be(actor);
        row.ActorName.Should().Be("Alex");
    }

    [Fact]
    public async Task GetReads_FiltersByActorSubjectIdAndReturnsTheActor()
    {
        var actor = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await using (var db = _db.CreateContext())
        {
            db.ReadAccessLog.Add(new ReadAccessLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                Endpoint = "GET /api/v4/sensor-glucoses",
                StatusCode = 200,
                ActorSubjectId = actor,
                ActorName = "Alex",
                CreatedAt = now.AddMinutes(-1),
            });
            db.ReadAccessLog.Add(new ReadAccessLogEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                Endpoint = "GET /api/v4/sensor-glucoses",
                StatusCode = 200,
                ActorSubjectId = Guid.CreateVersion7(),
                CreatedAt = now.AddMinutes(-2),
            });
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetReadAccessAuditLog(
            now.AddHours(-1), now, actorSubjectId: actor);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var row = ok.Value.Should().BeOfType<PaginatedResponse<ReadAccessAuditDto>>().Subject
            .Data.Should().ContainSingle().Subject;
        row.ActorSubjectId.Should().Be(actor);
        row.ActorName.Should().Be("Alex");
    }

    // ── Config tests ────────────────────────────────────────────────

    [Fact]
    public async Task GetConfig_ReturnsCurrentConfig()
    {
        _configCache
            .Setup(c => c.GetConfigAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAuditConfig(true, 90, 365));

        var controller = CreateController(Scopes(Scope.AuditRead));

        var result = await controller.GetAuditConfig(CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var dto = ok.Value.Should().BeOfType<AuditConfigDto>().Subject;
        dto.ReadAuditEnabled.Should().BeTrue();
        dto.ReadAuditRetentionDays.Should().Be(90);
        dto.MutationAuditRetentionDays.Should().Be(365);
    }

    [Fact]
    public async Task UpdateConfig_CreatesConfigIfNoneExists()
    {
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            ReadAuditRetentionDays = 30,
            MutationAuditRetentionDays = 180,
        }, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var dto = ok.Value.Should().BeOfType<AuditConfigDto>().Subject;
        dto.ReadAuditEnabled.Should().BeTrue();
        dto.ReadAuditRetentionDays.Should().Be(30);
        dto.MutationAuditRetentionDays.Should().Be(180);

        // Verify persisted
        await using var db = _db.CreateContext();
        var entity = await db.TenantAuditConfig.SingleOrDefaultAsync(c => c.TenantId == TenantId);
        entity.Should().NotBeNull();
        entity!.ReadAuditEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task UpdateConfig_UpdatesExistingConfig()
    {
        // Pre-seed a config
        await using (var db = _db.CreateContext())
        {
            db.TenantAuditConfig.Add(new TenantAuditConfigEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                ReadAuditEnabled = false,
                ReadAuditRetentionDays = 30,
                MutationAuditRetentionDays = 90,
                SysCreatedAt = DateTime.UtcNow,
                SysUpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            ReadAuditRetentionDays = 60,
            MutationAuditRetentionDays = 365,
        }, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var dto = ok.Value.Should().BeOfType<AuditConfigDto>().Subject;
        dto.ReadAuditEnabled.Should().BeTrue();
        dto.ReadAuditRetentionDays.Should().Be(60);

        // Verify only one row exists (updated, not duplicated)
        await using var db2 = _db.CreateContext();
        var count = await db2.TenantAuditConfig.CountAsync(c => c.TenantId == TenantId);
        count.Should().Be(1);
    }

    [Fact]
    public async Task UpdateConfig_InvalidatesCache_WhenTheSaveThrows()
    {
        var controller = CreateController(Scopes(Scope.AuditManage), store: new SavesAndThrows());

        var update = () => controller.UpdateAuditConfig(new AuditConfigDto { ReadAuditEnabled = true }, CancellationToken.None);

        await update.Should().ThrowAsync<IOException>();
        _configCache.Verify(c => c.Invalidate(TenantId), Times.Once);
    }

    private sealed class SavesAndThrows : IAuditConfigStore
    {
        public Task<TenantAuditConfig> GetAsync(CancellationToken ct = default) => Task.FromResult(TenantAuditConfig.Unset);

        public Task<int?> GetSoftDeleteRetentionDaysAsync(CancellationToken ct = default) => Task.FromResult<int?>(null);

        public Task<TenantAuditConfig> SaveAsync(TenantAuditConfig config, CancellationToken ct = default) => throw new IOException();
    }

    [Fact]
    public async Task UpdateConfig_InvalidatesCache()
    {
        var controller = CreateController(Scopes(Scope.AuditManage));

        await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
        }, CancellationToken.None);

        _configCache.Verify(c => c.Invalidate(TenantId), Times.Once);
    }

    // ── Retention-ordering validation ───────────────────────────────
    // Mutation audit retention must cover the effective soft-delete window; otherwise
    // audit rows age out while the soft-deleted entities they describe still live,
    // losing user-delete attribution. The effective window is the tenant's configured
    // value, or the instance default (30d here, floored at 7d) when unset or when no
    // retention row exists — matching SoftDeleteCleanupJob. A null (infinite) audit
    // retention always covers it. The symmetric direction (rejecting a soft-delete
    // retention bump that exceeds audit retention) will land when the
    // TenantDataRetentionConfig update endpoint exists.

    private async Task SeedSoftDeleteRetentionAsync(int? days)
    {
        await using var db = _db.CreateContext();
        db.TenantDataRetentionConfig.Add(new TenantDataRetentionConfigEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            SoftDeleteRetentionDays = days,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task UpdateConfig_AuditShorterThanSoftDelete_Returns400()
    {
        await SeedSoftDeleteRetentionAsync(30);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 10,
        }, CancellationToken.None);

        var bad = result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        var payload = bad.Detail;
        payload.Should().Contain("10");
        payload.Should().Contain("30");
    }

    [Fact]
    public async Task UpdateConfig_AuditEqualToSoftDelete_Returns200()
    {
        await SeedSoftDeleteRetentionAsync(30);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 30,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task UpdateConfig_AuditLongerThanSoftDelete_Returns200()
    {
        await SeedSoftDeleteRetentionAsync(30);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 90,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task UpdateConfig_AuditNullWithFiniteSoftDelete_Returns200()
    {
        await SeedSoftDeleteRetentionAsync(30);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = null,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task UpdateConfig_FiniteAuditBelowDefault_NullSoftDelete_Returns400()
    {
        // Null soft-delete retention is not "infinite" — the cleanup service falls back to
        // the instance default (30d), so audit retention must still cover that window.
        await SeedSoftDeleteRetentionAsync(null);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 10,
        }, CancellationToken.None);

        var bad = result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        var payload = bad.Detail;
        payload.Should().Contain("10");
        payload.Should().Contain("30");
    }

    [Fact]
    public async Task UpdateConfig_NullAuditWithNullSoftDelete_Returns200()
    {
        await SeedSoftDeleteRetentionAsync(null);
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = null,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task UpdateConfig_FiniteAuditBelowDefault_NoRetentionRow_Returns400()
    {
        // No TenantDataRetentionConfig row at all: the cleanup service still purges
        // soft-deleted rows at the instance default (30d), so the validator must reject a
        // shorter audit retention rather than skip the check. Otherwise a user-delete's
        // audit row ages out at 10d while the entity lives to 30d, and a connector resync
        // silently recreates it.
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 10,
        }, CancellationToken.None);

        var bad = result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        var payload = bad.Detail;
        payload.Should().Contain("10");
        payload.Should().Contain("30");
    }

    [Fact]
    public async Task UpdateConfig_FiniteAuditAtDefault_NoRetentionRow_Returns200()
    {
        var controller = CreateController(Scopes(Scope.AuditManage));

        var result = await controller.UpdateAuditConfig(new AuditConfigDto
        {
            ReadAuditEnabled = true,
            MutationAuditRetentionDays = 30,
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    // ── Read limits ─────────────────────────────────────────────────
    //
    // Both audit reads page in EF rather than through a repository, so the clamp is observed on
    // the pagination the response reports, which is the same value the query was given.

    [Fact]
    public async Task GetMutations_LimitAtCeiling_IsUnchanged()
    {
        var result = await CreateController(Scopes(Scope.AuditRead)).GetMutationAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, V4ReadLimits.MaxPageSize, 0);

        PaginationOf<MutationAuditDto>(result).Should().BeEquivalentTo(
            new PaginationInfo(V4ReadLimits.MaxPageSize, 0, 0));
    }

    [Fact]
    public async Task GetMutations_LimitAboveCeiling_IsClamped()
    {
        var result = await CreateController(Scopes(Scope.AuditRead)).GetMutationAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, V4ReadLimits.MaxPageSize + 1, -1);

        PaginationOf<MutationAuditDto>(result).Should().BeEquivalentTo(
            new PaginationInfo(V4ReadLimits.MaxPageSize, 0, 0));
    }

    [Fact]
    public async Task GetReads_LimitAtCeiling_IsUnchanged()
    {
        var result = await CreateController(Scopes(Scope.AuditRead)).GetReadAccessAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, V4ReadLimits.MaxPageSize, 0);

        PaginationOf<ReadAccessAuditDto>(result).Should().BeEquivalentTo(
            new PaginationInfo(V4ReadLimits.MaxPageSize, 0, 0));
    }

    [Fact]
    public async Task GetReads_LimitAboveCeiling_IsClamped()
    {
        var result = await CreateController(Scopes(Scope.AuditRead)).GetReadAccessAuditLog(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, V4ReadLimits.MaxPageSize + 1, -1);

        PaginationOf<ReadAccessAuditDto>(result).Should().BeEquivalentTo(
            new PaginationInfo(V4ReadLimits.MaxPageSize, 0, 0));
    }

    private static PaginationInfo PaginationOf<T>(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PaginatedResponse<T>>().Subject
            .Pagination;
}
