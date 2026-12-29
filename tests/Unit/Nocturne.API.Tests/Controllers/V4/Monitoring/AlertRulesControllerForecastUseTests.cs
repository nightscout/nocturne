using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class AlertRulesControllerForecastUseTests
{
    private const string Forecast = """{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}""";
    private const string Low = """{"type": "threshold", "threshold": {"operator": "<", "value": 54}}""";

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

    private static AlertForecastUse Classify(object? condition) =>
        Create().ClassifyForecastUse(new ForecastUseRequest { Condition = condition })
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ForecastUseResponse>().Subject.ForecastUse;

    [NativeTheory]
    [InlineData("and", AlertForecastUse.Required)]
    [InlineData("or", AlertForecastUse.Partly)]
    public void The_editor_is_told_how_much_of_its_tree_needs_the_forecast(string op, AlertForecastUse use)
    {
        var tree = JsonDocument.Parse(
            $$$"""{"type": "composite", "composite": {"operator": "{{{op}}}", "conditions": [{{{Forecast}}}, {{{Low}}}]}}""");

        Classify(tree.RootElement).Should().Be(use);
    }

    [Fact]
    public void No_tree_needs_nothing()
    {
        Classify(null).Should().Be(AlertForecastUse.None);
    }
}
