using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class AlertRulesControllerSettingOptionsTests
{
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
            SettableTenantAccessor.Resolved(db.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            Mock.Of<IAlertRuleConditionValidator>(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(),
            TimeProvider.System);
    }

    [Fact]
    public void The_options_are_what_the_validators_accept()
    {
        var response = Create().GetSettingOptions().Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleSettingOptionsResponse>().Subject;

        response.OnUnknownValues.Should().Equal(AlertRuleOnUnknown.All);
        response.OnUnknownValues.Should().Contain(response.DefaultOnUnknown);
        response.OnUnknownValues.Should().OnlyContain(v => AlertRuleOnUnknown.IsKnown(v));
        response.DefaultGlucoseFreshnessMinutes.Should().Be(AlertRuleGlucoseFreshness.DefaultMinutes);
        AlertRuleGlucoseFreshness.IsValid(response.DefaultGlucoseFreshnessMinutes).Should().BeTrue();
        AlertRuleGlucoseFreshness.IsValid(response.MinGlucoseFreshnessMinutes).Should().BeTrue();
        AlertRuleGlucoseFreshness.IsValid(response.MaxGlucoseFreshnessMinutes).Should().BeTrue();
        AlertRuleGlucoseFreshness.IsValid(response.MaxGlucoseFreshnessMinutes + 1).Should().BeFalse();
        AlertRuleGlucoseFreshness.IsValid(response.MinGlucoseFreshnessMinutes - 1).Should().BeFalse();
    }

    /// <summary>
    /// A condition with a duration of its own cannot also be held for a time, and an alert closes on the
    /// opposite of its condition only where the condition has one.
    /// </summary>
    [Fact]
    public void A_preset_offers_a_wait_on_a_level_or_a_rate_and_closes_on_the_opposite_where_there_is_one()
    {
        var presets = Create().GetPresets().Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<List<AlertPresetResponse>>().Subject;

        presets.Where(p => p.CanWait).Select(p => p.Id)
            .Should().BeEquivalentTo("urgent_low", "low", "high", "falling_fast", "rising_fast");
        presets.Where(p => !p.AutoResolve).Select(p => p.Id)
            .Should().BeEquivalentTo("falling_fast", "rising_fast", "no_readings", "urgent_low_soon", "loop_not_running");
    }

    [NativeFact]
    public void The_renotify_limits_are_the_engines()
    {
        var response = Create().GetSettingOptions().Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleSettingOptionsResponse>().Subject;
        var engine = RustAlertEngine.RenotifyLimits();

        response.MinRenotifyIntervalMinutes.Should().Be(engine.MinIntervalMinutes);
        response.MaxRenotifyIntervalMinutes.Should().Be(engine.MaxIntervalMinutes);
        response.MaxRenotifySteps.Should().Be(engine.MaxSteps);
        response.MinRenotifyStepAfter.Should().Be(engine.MinStepAfter);
        response.MinRenotifyLevel.Should().Be(engine.MinLevel);
        response.MaxRenotifyLevel.Should().Be(engine.MaxLevel);
        response.MinRenotifyIntervalMinutes.Should().BePositive();
        response.MaxRenotifyIntervalMinutes.Should().BeGreaterThan(response.MinRenotifyIntervalMinutes);
        response.MaxRenotifySteps.Should().BePositive();
        response.MaxRenotifyLevel.Should().BeGreaterThan(response.MinRenotifyLevel);
    }
}
