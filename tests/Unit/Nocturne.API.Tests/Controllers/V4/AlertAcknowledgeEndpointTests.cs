using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class AlertAcknowledgeEndpointTests
{
    private readonly DbContextOptions<NocturneDbContext> _options;
    private readonly Mock<INocturneDbContextFactory> _contextFactoryMock = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgementServiceMock = new();
    private readonly Mock<IAlertDeliveryService> _deliveryServiceMock = new();
    private readonly ITenantAccessor _tenantAccessor;
    private readonly Mock<ILogger<AlertsController>> _loggerMock = new();

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _subjectId = Guid.NewGuid();

    public AlertAcknowledgeEndpointTests()
    {
        _options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alerts_ack_endpoint_tests_{Guid.NewGuid()}")
            .Options;
        using (var db = new NocturneDbContext(_options))
        {
            db.Database.EnsureCreated();
        }
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgeAllAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync([]);

        _tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        // The controller disposes the context (await using), so hand out a fresh
        // tenant-scoped context per call against the shared in-memory store.
        _contextFactoryMock
            .Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var ctx = new NocturneDbContext(_options) { TenantId = _tenantId };
                return ValueTask.FromResult(ctx);
            });
    }

    private AlertReceiptService Receipts =>
        new(_contextFactoryMock.Object, new OAuthGrantRepository(_contextFactoryMock.Object), TimeProvider.System);

    private AlertsController CreateController()
    {
        var controller = new AlertsController(
            _contextFactoryMock.Object,
            _acknowledgementServiceMock.Object,
            _deliveryServiceMock.Object,
            Mock.Of<IAlertSnoozeService>(),
            _tenantAccessor,
            _loggerMock.Object, time: TimeProvider.System);

        var httpContext = new DefaultHttpContext();
        httpContext.SetAuthContext(new AuthContext { IsAuthenticated = true, SubjectId = _subjectId });
        httpContext.SetGrantedScopes(new HashSet<string> { Scope.DeviceNotify });
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return controller;
    }

    private async Task<Guid> SeedExcursionAsync(Guid? tenantId = null, bool isTest = false)
    {
        var t = tenantId ?? _tenantId;
        await using var db = new NocturneDbContext(_options);
        db.TenantId = t;
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = t,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        db.AlertExcursions.Add(excursion);
        if (isTest)
        {
            excursion.EndedAt = DateTime.UtcNow.AddSeconds(90);
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = Guid.NewGuid(),
                TenantId = t,
                AlertExcursionId = excursion.Id,
                Status = "triggered",
                TriggeredAt = excursion.StartedAt,
                IsTest = true,
            });
        }
        await db.SaveChangesAsync();
        return excursion.Id;
    }

    // ---- AcknowledgeExcursion ----

    [Fact]
    public async Task AcknowledgeAll_RecordsThatTheMemberSawEachAlarmItAnswered_AndNoOther()
    {
        var first = await SeedExcursionAsync();
        var second = await SeedExcursionAsync();
        await SeedExcursionAsync();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgeAllAsync(
                _tenantId, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync([first, second]);

        await CreateController().Acknowledge(new AcknowledgeRequest(), Receipts, CancellationToken.None);

        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        (await db.AlertExcursionReceipts.Select(r => r.AlertExcursionId).ToListAsync())
            .Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task AcknowledgeExcursion_RecordsThatTheMemberSawIt()
    {
        var excursionId = await SeedExcursionAsync();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync(AlertAcknowledgementOutcome.Muted);

        await CreateController().AcknowledgeExcursion(
            excursionId, new AcknowledgeRequest(), Receipts, CancellationToken.None);

        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        var receipt = await db.AlertExcursionReceipts.SingleAsync();
        receipt.AlertExcursionId.Should().Be(excursionId);
        receipt.ActorKind.Should().Be(AlertActorKind.Member);
        receipt.ActorId.Should().Be(_subjectId);
    }

    [Fact]
    public async Task AcknowledgeExcursion_WithAnAnswerFromBeforeTheAlertWasSentAgain_SaysSo_AndRecordsNoReceipt()
    {
        var excursionId = await SeedExcursionAsync();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgeExcursionAsync(
                It.IsAny<Guid>(), excursionId, It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync(AlertAcknowledgementOutcome.SentAgain);

        var result = await CreateController().AcknowledgeExcursion(
            excursionId, new AcknowledgeRequest(), Receipts, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value;
        JsonSerializer.Serialize(body).Should().Contain("\"sent_again\"");
        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        (await db.AlertExcursionReceipts.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AcknowledgeExcursion_ExistingExcursion_PassesCallerAuthorityAndReturnsOutcome()
    {
        var excursionId = await SeedExcursionAsync();
        var controller = CreateController();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync(AlertAcknowledgementOutcome.Muted);

        var result = await controller.AcknowledgeExcursion(
            excursionId, new AcknowledgeRequest(), Receipts, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<AcknowledgeExcursionResponse>()
            .Which.Outcome.Should().Be(AlertAcknowledgementOutcome.Muted);
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                _tenantId,
                excursionId,
                It.IsAny<string>(),
                It.Is<AlertAcknowledgementAuthority>(a =>
                    a.SubjectId == _subjectId && a.GrantedScopes.SetEquals(new[] { Scope.DeviceNotify })),
                true,
                It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_MachineCallerWithNoNameClaim_UsesRequestLabel()
    {
        var excursionId = await SeedExcursionAsync();
        var controller = CreateController();

        await controller.AcknowledgeExcursion(
            excursionId, new AcknowledgeRequest { AcknowledgedBy = "user:bob" }, Receipts, CancellationToken.None);

        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:bob", It.IsAny<AlertAcknowledgementAuthority>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_NoAcknowledgedBy_DefaultsToUnknown()
    {
        var excursionId = await SeedExcursionAsync();
        var controller = CreateController();

        await controller.AcknowledgeExcursion(excursionId, new AcknowledgeRequest(), Receipts, CancellationToken.None);

        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "unknown", It.IsAny<AlertAcknowledgementAuthority>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task AcknowledgeExcursion_ATestFireStillFlashingOnADevice_IsAcknowledged()
    {
        var excursionId = await SeedExcursionAsync(isTest: true);

        var result = await CreateController().AcknowledgeExcursion(
            excursionId, new AcknowledgeRequest { AcknowledgedBy = "user:bob" }, Receipts, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, "user:bob", It.IsAny<AlertAcknowledgementAuthority>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task MarkSeen_ByACallerWithNoCredential_IsForbidden()
    {
        var excursionId = await SeedExcursionAsync();
        var controller = CreateController();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        (await controller.MarkSeen(excursionId, Receipts, CancellationToken.None)).Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task AcknowledgeExcursion_UnknownExcursion_ReturnsNotFound()
    {
        // Arrange
        await SeedExcursionAsync();
        var controller = CreateController();
        var request = new AcknowledgeRequest { AcknowledgedBy = "user:bob" };

        // Act
        var result = await controller.AcknowledgeExcursion(Guid.NewGuid(), request, Receipts, CancellationToken.None);

        // Assert
        result.Result.Should().BeOfType<NotFoundResult>();
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Never);
    }

    [Fact]
    public async Task AcknowledgeExcursion_OtherTenantsExcursion_ReturnsNotFound()
    {
        // Arrange — excursion exists but belongs to a different tenant; the
        // tenant-scoped context's query filter must hide it (404, not leak).
        var excursionId = await SeedExcursionAsync(tenantId: Guid.NewGuid());
        var controller = CreateController();
        var request = new AcknowledgeRequest { AcknowledgedBy = "user:bob" };

        // Act
        var result = await controller.AcknowledgeExcursion(excursionId, request, Receipts, CancellationToken.None);

        // Assert
        result.Result.Should().BeOfType<NotFoundResult>();
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Never);
    }

    // ---- Acknowledge (all) ----

    [Fact]
    public async Task Acknowledge_CallsServiceForTenant_AndReturnsNoContent()
    {
        // Arrange
        var controller = CreateController();
        var request = new AcknowledgeRequest { AcknowledgedBy = "user:bob" };

        // Act
        var result = await controller.Acknowledge(request, Receipts, CancellationToken.None);

        // Assert
        result.Should().BeOfType<NoContentResult>();
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeAllAsync(_tenantId, "user:bob", It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    // ---- GetActiveAlerts ----

    private async Task SeedActiveAlertAsync()
    {
        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        var rule = new AlertRuleEntity { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Low" };
        db.AlertRules.Add(rule);
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            AlertRuleId = rule.Id,
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task GetActiveAlerts_ShowsEachAlertAsItsOwnRulesWithWhoAcknowledgedItAndWhatItWaitsFor()
    {
        var acknowledgedAt = DateTime.UtcNow.AddMinutes(-2);
        var heldSince = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            void Add(
                string name, AlertConditionType type, AlertRuleSeverity severity, string? acknowledgedBy, DateTime? held)
            {
                var rule = new AlertRuleEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantId,
                    Name = name,
                    ConditionType = type,
                    Severity = severity,
                };
                db.AlertRules.Add(rule);
                db.AlertExcursions.Add(new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantId,
                    AlertRuleId = rule.Id,
                    StartedAt = DateTime.UtcNow.AddMinutes(-5),
                    AcknowledgedAt = acknowledgedBy is null ? null : acknowledgedAt,
                    AcknowledgedBy = acknowledgedBy,
                });
                db.AlertTrackerState.Add(new AlertTrackerStateEntity
                {
                    AlertRuleId = rule.Id,
                    TenantId = _tenantId,
                    State = "active",
                    HeldSince = held,
                    HeldFacts = held is null ? null : "glucose:stale",
                });
            }
            Add("Low soon", AlertConditionType.Predicted, AlertRuleSeverity.Critical, "Alex", held: null);
            Add("Rising", AlertConditionType.RateOfChange, AlertRuleSeverity.Info, null, heldSince);
            await db.SaveChangesAsync();
        }

        var active = Active(await CreateController().GetActiveAlerts(CancellationToken.None));

        active.Select(a => (a.RuleName, a.ConditionType, a.Severity, a.AcknowledgedBy, a.Hold?.Since)).Should().BeEquivalentTo(
            [
                ("Low soon", AlertConditionType.Predicted, AlertRuleSeverity.Critical, "Alex", (DateTime?)null),
                ("Rising", AlertConditionType.RateOfChange, AlertRuleSeverity.Info, null, heldSince),
            ]);
    }

    [Fact]
    public async Task GetActiveAlerts_ListsTheOpenAlertsNewestFirst_AndMarksThoseTheCallerMuted()
    {
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            void Add(string name, int startedMinutesAgo, Guid? mutedBy = null, bool ended = false)
            {
                var rule = new AlertRuleEntity { Id = Guid.NewGuid(), TenantId = _tenantId, Name = name };
                var excursion = new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantId,
                    AlertRuleId = rule.Id,
                    StartedAt = DateTime.UtcNow.AddMinutes(-startedMinutesAgo),
                    EndedAt = ended ? DateTime.UtcNow.AddMinutes(-1) : null,
                };
                db.AlertRules.Add(rule);
                db.AlertExcursions.Add(excursion);
                if (mutedBy is { } subject)
                    db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = _tenantId,
                        AlertExcursionId = excursion.Id,
                        SubjectId = subject,
                    });
            }
            Add("Muted by the caller", 30, mutedBy: _subjectId);
            Add("Over", 20, ended: true);
            Add("Muted by someone else", 10, mutedBy: Guid.NewGuid());
            await db.SaveChangesAsync();
        }

        var active = Active(await CreateController().GetActiveAlerts(CancellationToken.None));

        active.Select(a => (a.RuleName, a.MutedByCaller)).Should().Equal(
            ("Muted by someone else", false),
            ("Muted by the caller", true));
    }

    [Fact]
    public async Task GetActiveAlerts_NamesWhoSawAndAcknowledgedAnAlertToAMember_AndShowsAGuestLinkOnlyItsOwnReceipt()
    {
        var seen = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        var (member, guest) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var rule = new AlertRuleEntity { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Low" };
            var excursion = new AlertExcursionEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertRuleId = rule.Id,
                StartedAt = seen.AddMinutes(-5),
                AcknowledgedAt = seen,
                AcknowledgedBy = "Alex",
            };
            AlertExcursionReceiptEntity Receipt(AlertActorKind kind, Guid actor, string? label, int minute) => new()
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertExcursionId = excursion.Id,
                ActorKind = kind,
                ActorId = actor,
                ActorLabel = label,
                SeenAt = seen.AddMinutes(minute),
            };
            db.Subjects.Add(new SubjectEntity { Id = member, Name = "Alex", IsActive = true });
            db.AlertRules.Add(rule);
            db.AlertExcursions.Add(excursion);
            db.AlertExcursionReceipts.AddRange(
                Receipt(AlertActorKind.Guest, guest, "Babysitter", 3),
                Receipt(AlertActorKind.Member, member, null, 1),
                Receipt(AlertActorKind.Guest, Guid.NewGuid(), "School", 2));
            await db.SaveChangesAsync();
        }
        var link = CreateController();
        link.HttpContext.SetAuthContext(new AuthContext { IsAuthenticated = true, AuthType = AuthType.Guest, TokenId = guest });

        var toMember = Active(await CreateController().GetActiveAlerts(CancellationToken.None)).Single();
        var toGuest = Active(await link.GetActiveAlerts(CancellationToken.None)).Single();

        toMember.AcknowledgedBy.Should().Be("Alex");
        toMember.Receipts.Select(r => r.ActorLabel).Should().Equal("Alex", "School", "Babysitter");
        (toGuest.AcknowledgedAt, toGuest.AcknowledgedBy).Should().Be(((DateTime?)seen, (string?)null));
        toGuest.Receipts.Select(r => r.ActorLabel).Should().Equal("Babysitter");
    }

    private static List<ActiveExcursionResponse> Active(ActionResult<List<ActiveExcursionResponse>> result) =>
        (List<ActiveExcursionResponse>)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveAlerts_ServesWhetherTheCallersOwnAcknowledgementReachesEveryone(bool forEveryone)
    {
        await SeedActiveAlertAsync();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgesForEveryoneAsync(
                _tenantId,
                It.Is<AlertAcknowledgementAuthority>(a =>
                    a.SubjectId == _subjectId && a.GrantedScopes.SetEquals(new[] { Scope.DeviceNotify })),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(forEveryone);

        var result = await CreateController().GetActiveAlerts(CancellationToken.None);

        Active(result).Should().ContainSingle().Which.AcknowledgesForEveryone.Should().Be(forEveryone);
    }

    [Fact]
    public async Task GetActiveAlerts_ServesTheOriginOfTheCallersOwnMute_AndOfNobodyElses()
    {
        await SeedActiveAlertAsync();
        await SeedActiveAlertAsync();
        var givenAt = DateTime.UtcNow.AddMinutes(-2);
        Guid own;
        DateTime mutedAt;
        await using (var db = new NocturneDbContext(_options) { TenantId = _tenantId })
        {
            var ids = await db.AlertExcursions.Select(e => e.Id).ToListAsync();
            own = ids[0];
            AlertExcursionMuteEntity Mute(Guid excursionId, Guid subjectId, string app) => new()
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertExcursionId = excursionId,
                SubjectId = subjectId,
                App = app,
                GivenAt = givenAt,
            };
            db.AlertExcursionMutes.AddRange(
                Mute(ids[0], _subjectId, "Phone app"),
                Mute(ids[0], Guid.NewGuid(), "Another member's app"),
                Mute(ids[1], Guid.NewGuid(), "Another member's app"));
            await db.SaveChangesAsync();
            mutedAt = (await db.AlertExcursionMutes.SingleAsync(m => m.SubjectId == _subjectId)).CreatedAt;
        }

        var alerts = Active(await CreateController().GetActiveAlerts(CancellationToken.None)).ToDictionary(a => a.Id == own);

        alerts[true].Should().BeEquivalentTo(new
        {
            MutedByCaller = true,
            MutedAt = (DateTime?)mutedAt,
            MutedApp = "Phone app",
            MuteGivenAt = (DateTime?)givenAt,
        });
        alerts[false].Should().BeEquivalentTo(new
        {
            MutedByCaller = false,
            MutedAt = (DateTime?)null,
            MutedApp = (string?)null,
            MuteGivenAt = (DateTime?)null,
        });
    }

    [Fact]
    public async Task GetActiveAlerts_LeavesWhoTheAcknowledgementReachesToTheServiceForACallerWithNoSubject()
    {
        await SeedActiveAlertAsync();
        _acknowledgementServiceMock
            .Setup(s => s.AcknowledgesForEveryoneAsync(
                _tenantId, It.Is<AlertAcknowledgementAuthority>(a => a.SubjectId == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var controller = CreateController();
        controller.HttpContext.SetAuthContext(new AuthContext { IsAuthenticated = true });

        var result = await controller.GetActiveAlerts(CancellationToken.None);

        Active(result).Should().ContainSingle().Which.AcknowledgesForEveryone.Should().BeTrue();
    }

    [Fact]
    public async Task GetActiveAlerts_WithNothingActive_DoesNotAskWhoTheAcknowledgementReaches()
    {
        var result = await CreateController().GetActiveAlerts(CancellationToken.None);

        Active(result).Should().BeEmpty();
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgesForEveryoneAsync(
                It.IsAny<Guid>(), It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Acknowledge_PassesTheAppAndTheTimeOfTheRequest_ForOneAlertAndForAll()
    {
        var excursionId = await SeedExcursionAsync();
        var givenAt = new DateTimeOffset(2026, 9, 3, 13, 0, 0, TimeSpan.FromHours(10));
        var request = new AcknowledgeRequest { App = "Phone app", GivenAt = givenAt };
        var origin = new AcknowledgementOrigin("Phone app", new DateTime(2026, 9, 3, 3, 0, 0, DateTimeKind.Utc));

        await CreateController().AcknowledgeExcursion(excursionId, request, Receipts, CancellationToken.None);
        await CreateController().Acknowledge(request, Receipts, CancellationToken.None);

        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeExcursionAsync(
                _tenantId, excursionId, It.IsAny<string>(), It.IsAny<AlertAcknowledgementAuthority>(), true,
                It.IsAny<CancellationToken>(), origin),
            Times.Once);
        _acknowledgementServiceMock.Verify(
            s => s.AcknowledgeAllAsync(_tenantId, It.IsAny<string>(), It.IsAny<CancellationToken>(), origin), Times.Once);
    }
}
