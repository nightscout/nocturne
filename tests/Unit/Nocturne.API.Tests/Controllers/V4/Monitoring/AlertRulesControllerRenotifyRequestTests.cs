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

        var response = await CreateAsync(host, renotify);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        await using var db = Context(database);
        var stored = AlertRenotify.FromStored((await db.AlertRules.AsNoTracking().SingleAsync()).Renotify);
        (stored!.IntervalMinutes, stored.Steps.Count).Should().Be((10, 0));
    }

    [NativeTheory]
    [InlineData("""{"intervalMinutes":10,"steps":[{"after":1,"level":1},{"after":3,"level":2}]}""", 2, HttpStatusCode.Created)]
    [InlineData("""{"intervalMinutes":10,"steps":[{"after":1,"level":1},{"after":3,"level":2}]}""", 3, HttpStatusCode.BadRequest)]
    [InlineData("""{"intervalMinutes":10}""", 1, HttpStatusCode.BadRequest)]
    public async Task A_channel_may_wait_only_for_a_level_the_repeats_reach(
        string renotify, int fromLevel, HttpStatusCode expected)
    {
        using var host = BuildHost(Guid.NewGuid().ToString());

        var response = await CreateAsync(host, renotify,
            $$"""[{"channelType":"webhook","destination":"https://example.test/first"},{"channelType":"webhook","destination":"https://example.test/later","fromLevel":{{fromLevel}}}]""");

        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
    }

    [NativeFact]
    public async Task A_repeat_with_a_null_step_is_refused()
    {
        var database = Guid.NewGuid().ToString();
        using var host = BuildHost(database);

        var response = await CreateAsync(host, """{"intervalMinutes":10,"steps":[null]}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        await using var db = Context(database);
        (await db.AlertRules.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    private static Task<HttpResponseMessage> CreateAsync(IHost host, string renotify, string channels = "[]") =>
        host.GetTestClient().PostAsync(Route, new StringContent(
            $$"""{"name":"Low","conditionType":"threshold","conditionParams":{"schema_version":2,"operator":"<","value":70},"renotify":{{renotify}},"channels":{{channels}}}""",
            Encoding.UTF8, "application/json"));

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
            new AlertRuleConditionValidator(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(),
                Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();

        return ControllerPipelineHost.For(
            controller,
            services =>
            {
                services.AddRequestValidation();
            },
            options => options.AddNocturneBindingConventions());
    }
}
