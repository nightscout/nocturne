using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Drives turning a rule on or off through routing and MVC model binding, which a direct call on the
/// controller skips: a body that does not say the state must not turn the rule off.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerEnabledRequestTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaab");

    private static readonly Guid RuleId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbc");

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"enabled":null}""")]
    [InlineData("""{"isEnabled":true}""")]
    [InlineData("")]
    public async Task A_body_that_does_not_say_the_state_is_refused_and_leaves_the_rule_on(string body)
    {
        var (status, enabled) = await PutAsync(body);

        status.Should().Be(HttpStatusCode.BadRequest);
        enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_body_that_says_off_turns_the_rule_off()
    {
        var (status, enabled) = await PutAsync("""{"enabled":false}""");

        status.Should().Be(HttpStatusCode.OK);
        enabled.Should().BeFalse();
    }

    private static async Task<(HttpStatusCode Status, bool Enabled)> PutAsync(string body)
    {
        var database = Guid.NewGuid().ToString();
        await using (var seed = Context(database))
        {
            seed.AlertRules.Add(new AlertRuleEntity
            {
                Id = RuleId,
                TenantId = Tenant,
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
                IsEnabled = true,
            });
            await seed.SaveChangesAsync();
        }

        using var host = BuildHost(database);
        var response = await host.GetTestClient().PutAsync(
            $"/api/v4/alert-rules/{RuleId}/enabled", new StringContent(body, Encoding.UTF8, "application/json"));

        await using var db = Context(database);
        return (response.StatusCode, (await db.AlertRules.AsNoTracking().SingleAsync()).IsEnabled);
    }

    private static NocturneDbContext Context(string database) =>
        new(new DbContextOptionsBuilder<NocturneDbContext>().UseInMemoryDatabase(database).Options) { TenantId = Tenant };

    private static IHost BuildHost(string database)
    {
        var ctx = Context(database);
        var factory = new TestNocturneDbContextFactory(ctx);
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            factory,
            new TenantMembershipRepository(factory, AccountLinkRoutes.Off),
            new SubjectRepository(factory, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(factory),
            new AlertRuleRepository(factory, TimeProvider.System),
            new DndWindowRepository(factory, TimeProvider.System),
            SettableTenantAccessor.Resolved(Tenant),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(),
                Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();

        return ControllerPipelineHost.For(controller, configureMvc: options => options.AddNocturneBindingConventions());
    }
}
