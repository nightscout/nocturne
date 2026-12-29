using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class AlertRulesControllerAutoResolveOverlapTests
{
    private const string BelowTargetPlus15 = """{"type":"threshold","threshold":{"operator":"<","value_from":{"fact":"target_low","offset":15}}}""";

    private static AlertRulesController Create()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new NocturneDbContext(options) { TenantId = Guid.NewGuid() };
        var factory = new TestNocturneDbContextFactory(db);

        return new AlertRulesController(
            TestRelayGate.Off,
            factory,
            new TenantMembershipRepository(factory, AccountLinkRoutes.Off),
            new SubjectRepository(factory, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(factory),
            new AlertRuleRepository(factory, TimeProvider.System),
            new DndWindowRepository(factory, TimeProvider.System),
            SettableTenantAccessor.Resolved(db.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            Mock.Of<IAlertRuleConditionValidator>(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(),
            TimeProvider.System).AsOwner();
    }

    private static async Task<bool> OverlapsAsync(
        string condition, string autoResolve, TargetRangeSchedule? schedule, TargetRangeEntry? current = null, string scope = Scope.TherapyRead)
    {
        var targets = new Mock<ITargetRangeResolver>();
        targets.Setup(t => t.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(schedule);
        targets.Setup(t => t.FindBGTargetEntryAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        var controller = Create();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { scope };
        var answer = await controller.CheckAutoResolveOverlap(
            new AutoResolveOverlapRequest
            {
                Condition = JsonSerializer.Deserialize<JsonElement>(condition),
                AutoResolve = JsonSerializer.Deserialize<JsonElement>(autoResolve),
            },
            targets.Object, CancellationToken.None);
        return answer.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AutoResolveOverlapResponse>().Subject.Overlaps;
    }

    private static string Above(int value) => $$$"""{"type":"threshold","threshold":{"operator":">","value":{{{value}}}}}""";

    /// <summary>Each entry of the schedule counts, and the range in force now, which a temporary switch can set.</summary>
    [Fact]
    public async Task A_target_limit_is_read_from_every_entry_of_the_schedule_and_the_range_in_force()
    {
        var schedule = new TargetRangeSchedule { Entries = [new() { Low = 70, High = 180 }, new() { TimeAsSeconds = 3600, Low = 80, High = 180 }] };

        (await OverlapsAsync(BelowTargetPlus15, Above(90), schedule)).Should().BeTrue("80 + 15 is 95");
        (await OverlapsAsync(BelowTargetPlus15, Above(95), schedule)).Should().BeFalse();
        (await OverlapsAsync(BelowTargetPlus15, Above(95), schedule, new TargetRangeEntry { Low = 120, High = 180 })).Should().BeTrue();
        (await OverlapsAsync(BelowTargetPlus15, Above(90), schedule, scope: Scope.AlertsReadWrite))
            .Should().BeFalse("a caller who cannot read the profile learns nothing of its target");
        (await OverlapsAsync(BelowTargetPlus15, Above(85), null)).Should().BeFalse("with no schedule the target is 70");
    }
}
