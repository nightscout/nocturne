using System.Net;
using System.Text;
using FluentAssertions;
using FluentValidation;
using FluentValidation.AspNetCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Validators.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Drives a rule's repeat policy through MVC model binding and validation, which a direct call on
/// the controller skips.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerRenotifyRequestTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaab");
    private const string Route = "/api/v4/alert-rules";

    [NativeTheory]
    [InlineData("""{"intervalMinutes":10,"steps":null}""")]
    [InlineData("""{"intervalMinutes":10}""")]
    public async Task A_repeat_with_null_or_omitted_steps_saves_with_no_steps(string renotify)
    {
        var database = Guid.NewGuid().ToString();
        using var host = BuildHost(database);

        var response = await host.GetTestClient().PostAsync(Route, new StringContent(
            $$"""{"name":"Low","conditionType":"threshold","conditionParams":{"schema_version":2,"operator":"<","value":70},"renotify":{{renotify}}}""",
            Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        await using var db = Context(database);
        var stored = AlertRenotify.FromStored((await db.AlertRules.AsNoTracking().SingleAsync()).Renotify);
        (stored!.IntervalMinutes, stored.Steps.Count).Should().Be((10, 0));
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
            SettableTenantAccessor.Resolved(Tenant),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            new AlertRuleConditionValidator(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(),
                Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System);

        return ControllerPipelineHost.For(
            controller,
            services =>
            {
                services.AddFluentValidationAutoValidation();
                services.AddValidatorsFromAssemblyContaining<CreateAlertRuleRequestValidator>();
            },
            options => options.AddNocturneBindingConventions());
    }
}
