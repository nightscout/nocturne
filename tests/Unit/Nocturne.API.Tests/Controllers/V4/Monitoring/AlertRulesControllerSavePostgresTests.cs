using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// What a save does to the rows other rows name: a channel sent back keeps its row, and the rule editor
/// turns on no rule that reads a rule that is gone.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRulesControllerSavePostgresTests(AlertRulesControllerSavePostgresTests.Database database)
    : IClassFixture<AlertRulesControllerSavePostgresTests.Database>
{
    private const string Body = """{"schema_version":2,"operator":"<","value":70}""";

    public sealed class Database() : MigratedDatabase("alert_rule_save");

    private static string Reads(Guid rule) => $$"""{"schema_version":2,"alert_id":"{{rule}}","state":"firing"}""";

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant));

    private async Task<(AlertRulesController Controller, Guid Tenant)> CreateAsync(FirstTransactionFault? fault = null)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"save-{tenant:N}", "save-test");
        }

        var contexts = fault is null ? Contexts(tenant) : new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, tenant,
            npgsql: o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)), interceptors: [fault]));
        var alerts = new AlertRepository(contexts);
        var accessor = SettableTenantAccessor.Resolved(tenant);
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            contexts,
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            alerts,
            new AlertRuleRepository(contexts, TimeProvider.System),
            new DndWindowRepository(contexts, TimeProvider.System),
            accessor,
            new AlertReferenceService(alerts, accessor, NullLogger<AlertReferenceService>.Instance),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()) == RuleScopeClass.Low),
            new AlertRuleConditionValidator(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();
        return (controller, tenant);
    }

    private async Task<Guid> SeedRuleAsync(
        Guid tenant, AlertConditionType type, string body, bool enabled = true, params AlertRuleChannelWrite[] channels) =>
        await new AlertRuleRepository(Contexts(tenant), TimeProvider.System).CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(
                    "Low", null, type, body, RuleScopeClass.Low, AlertRuleSeverity.Warning, enabled, 0, false, false, null, "{}"),
                channels),
            CancellationToken.None);

    private static UpdateAlertRuleRequest Request(
        AlertConditionType type, string body, bool enabled = true, List<CreateAlertRuleChannelRequest>? channels = null) => new()
        {
            Name = "Low",
            ConditionType = type,
            ConditionParams = JsonSerializer.Deserialize<JsonElement>(body),
            IsEnabled = enabled,
            Channels = channels,
        };

    public static TheoryData<string> ChangesElsewhere => ["a channel added", "a channel removed", "turned off", "another threshold"];

    /// <summary>An editor opened before the change holds the rule as it was, and would write all of it back.</summary>
    [Theory]
    [MemberData(nameof(ChangesElsewhere))]
    public async Task A_save_from_an_editor_opened_before_a_change_is_refused_and_the_change_stays(string change)
    {
        var (controller, tenant) = await CreateAsync();
        var channel = new AlertRuleChannelWrite(ChannelType.Webhook, "https://example.com/one", null, null, null);
        var id = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, channels: channel);
        var opened = await ReadAsync(controller, id);
        var rules = new AlertRuleRepository(Contexts(tenant), TimeProvider.System);
        switch (change)
        {
            case "a channel added":
                await rules.AddChannelAsync(id, channel with { Destination = "https://example.com/two" }, CancellationToken.None);
                break;
            case "a channel removed":
                await rules.RemoveChannelAsync(id, opened.Channels.Single().Id, CancellationToken.None);
                break;
            case "turned off":
                await rules.SetEnabledAsync(id, false, CancellationToken.None);
                break;
            default:
                await rules.SetManagedFieldsAsync(
                    id, new AlertRuleManagedFields(ConditionParams: """{"schema_version":2,"operator":"<","value":80}"""), CancellationToken.None);
                break;
        }

        var changed = await ReadAsync(controller, id);
        var stale = Request(AlertConditionType.Threshold, Body, channels: Sent(opened));
        stale.Version = opened.Version;
        var refused = (await controller.UpdateRule(id, stale, CancellationToken.None)).Result;

        refused.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Should().Match<ProblemDetails>(p => p.Status == 409 && (string)p.Extensions["code"]! == "rule_changed");
        JsonSerializer.Serialize(await ReadAsync(controller, id)).Should().Be(JsonSerializer.Serialize(changed));

        stale.Version = changed.Version;
        (await controller.UpdateRule(id, stale, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
    }

    /// <summary>The editor stays open after a save, so the answer has the version the next save starts from.</summary>
    [Fact]
    public async Task A_second_save_starts_from_the_version_the_first_one_answered_with()
    {
        var (controller, tenant) = await CreateAsync();
        var id = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);
        var request = Request(AlertConditionType.Threshold, Body, channels: []);
        request.Version = (await ReadAsync(controller, id)).Version;
        request.Name = "Renamed";

        var saved = Value(await controller.UpdateRule(id, request, CancellationToken.None));

        saved.Version.Should().NotBe(request.Version);
        request.Version = saved.Version;
        request.Name = "Renamed again";
        Value(await controller.UpdateRule(id, request, CancellationToken.None)).Name.Should().Be("Renamed again");
    }

    /// <summary>
    /// The commit lands and reports a failure, and a channel is added before the answer is read back: the save is not
    /// taken for the change of another, and its answer does not pass for the rule with that channel.
    /// </summary>
    [Fact]
    public async Task A_save_answers_with_its_own_version_when_its_commit_reports_a_failure_and_a_channel_is_added_after_it()
    {
        var (tenant, id) = (Guid.Empty, Guid.Empty);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
            await new AlertRuleRepository(Contexts(tenant), TimeProvider.System).AddChannelAsync(
                id, new AlertRuleChannelWrite(ChannelType.Webhook, "https://example.com/added", null, null, null), CancellationToken.None));
        (var controller, tenant) = await CreateAsync(fault);
        id = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);
        var request = Request(AlertConditionType.Threshold, Body, channels: []);
        request.Version = (await ReadAsync(controller, id)).Version;
        request.Name = "Renamed";

        var saved = Value(await controller.UpdateRule(id, request, CancellationToken.None));

        fault.Fired.Should().BeTrue();
        saved.Name.Should().Be("Renamed");
        request.Version = saved.Version;
        (await controller.UpdateRule(id, request, CancellationToken.None)).Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(409);
        (await ReadAsync(controller, id)).Channels.Should().ContainSingle();
    }

    [Fact]
    public async Task A_save_without_a_version_replaces_the_rule_as_it_is()
    {
        var (controller, tenant) = await CreateAsync();
        var id = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);
        await new AlertRuleRepository(Contexts(tenant), TimeProvider.System).SetEnabledAsync(id, false, CancellationToken.None);

        Value(await controller.UpdateRule(id, Request(AlertConditionType.Threshold, Body), CancellationToken.None)).IsEnabled.Should().BeTrue();
    }

    private static AlertRuleResponse Value(ActionResult<AlertRuleResponse> answer) =>
        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AlertRuleResponse>().Subject;

    private static async Task<AlertRuleResponse> ReadAsync(AlertRulesController controller, Guid id) =>
        Value(await controller.GetRule(id, CancellationToken.None));

    private static List<CreateAlertRuleChannelRequest> Sent(AlertRuleResponse rule) =>
        [.. rule.Channels.Select(c => new CreateAlertRuleChannelRequest { ChannelType = c.ChannelType, Destination = c.Destination })];

    [Fact]
    public async Task Prelude_reads_a_rule_that_waits_for_a_delivery_as_firing_and_its_save_keeps_the_delivery()
    {
        var (controller, tenant) = await CreateAsync();
        var other = await SeedRuleAsync(tenant, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""");
        string Body(string state) =>
            $$$"""{"schema_version":2,"child":{"type":"alert_state","alert_state":{"alert_id":"{{{other}}}","state":"{{{state}}}"} } }""";
        var rule = await SeedRuleAsync(tenant, AlertConditionType.Not, Body("delivered"));
        var clients = new Mock<IOAuthClientRepository>();
        clients.Setup(c => c.FindByClientIdAsync("app", It.IsAny<CancellationToken>())).ReturnsAsync(new OAuthClientRecord(
            Guid.NewGuid(), tenant, "app", KnownOAuthClients.PreludeSoftwareId, null, null, null, null, null, true, [], default, default));
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(clients.Object).BuildServiceProvider(),
        };
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, ClientId = "app", TenantId = tenant };
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var read = (AlertRuleResponse)((OkObjectResult)(await controller.GetRule(rule, CancellationToken.None)).Result!).Value!;
        var body = JsonSerializer.Serialize(read.ConditionParams);
        body.Should().Contain("firing").And.NotContain("delivered");
        (await controller.UpdateRule(rule, Request(AlertConditionType.Not, body), CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();

        await using var db = Context(tenant);
        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule)).ConditionParams.Should().Contain("delivered");
    }

    [Fact]
    public async Task AChannelStopsWithTheAccessItsMemberHasWhenTheRuleIsStored()
    {
        var (controller, tenant) = await CreateAsync();
        var ends = DateTime.UtcNow.AddDays(2);
        Guid member;
        await using (var db = Context(tenant))
        {
            member = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Sitter");
            await db.TenantMembers.Where(m => m.SubjectId == member).ExecuteUpdateAsync(s => s.SetProperty(m => m.AccessEndsAt, ends));
        }

        // The request read the member before the end was set.
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Items = { ["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = member, TenantId = tenant } },
            },
        };
        var rule = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);

        (await controller.UpdateRule(rule, Request(
            AlertConditionType.Threshold, Body,
            channels: [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.DiscordChannel, Destination = "1234567890123456789" }]),
            CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();

        var channel = (await new AlertRepository(Contexts(tenant)).GetRuleAsync(rule, CancellationToken.None))!
            .Channels.Should().ContainSingle().Subject;
        channel.AddedBySubjectId.Should().Be(member);
        channel.StopsAt.Should().BeCloseTo(ends, TimeSpan.FromMilliseconds(1));
    }

    private async Task<bool?> EnabledAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant);
        return (await db.AlertRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == rule))?.IsEnabled;
    }

    private static void ShouldNameTheMissingRule(IActionResult? result)
    {
        var problem = result.Should().BeAssignableTo<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        problem.Value.Should().BeAssignableTo<ProblemDetails>()
            .Which.Extensions["issues"].Should().BeAssignableTo<IReadOnlyList<RustValidationIssue>>()
            .Which.Should().ContainSingle()
            .Which.Should().Be(new RustValidationIssue("condition", "alert_state", "not_found", "alert_id"));
    }

    [NativeFact]
    public async Task A_save_that_sends_the_stored_channels_back_writes_no_channel_row_and_keeps_its_invites()
    {
        var (controller, tenant) = await CreateAsync();
        const string Metadata = """{"zeta":1,"alpha":{"b":[1,2],"a":true}}""";
        var rule = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, channels:
        [
            new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null, "A", Metadata, "cipher-a"),
            new AlertRuleChannelWrite(ChannelType.TelegramDm, "864203571", Guid.NewGuid(), DateTime.UtcNow.AddDays(3), null),
        ]);
        await using (var db = Context(tenant))
        {
            var webhook = await db.AlertRuleChannels.SingleAsync(c => c.ChannelType == ChannelType.Webhook);
            db.AlertInvites.Add(new AlertInviteEntity
            {
                TenantId = tenant,
                CreatedBy = Guid.NewGuid(),
                Token = Guid.NewGuid().ToString("N"),
                AlertRuleChannelId = webhook.Id,
                ExpiresAt = DateTime.UtcNow.AddDays(1),
            });
            await db.SaveChangesAsync();
        }
        var before = await ChannelVersionsAsync(tenant);

        var saved = await controller.UpdateRule(rule, Request(AlertConditionType.Threshold, Body, channels:
        [
            new() { ChannelType = ChannelType.Webhook, Destination = "https://a.example", DestinationLabel = "A", Metadata = JsonSerializer.Deserialize<JsonElement>(Metadata) },
            new() { ChannelType = ChannelType.TelegramDm, Destination = "864203571" },
        ]), CancellationToken.None);

        saved.Result.Should().BeOfType<OkObjectResult>();
        before.Should().HaveCount(2);
        (await ChannelVersionsAsync(tenant)).Should().Equal(before);
        await using var read = Context(tenant);
        (await read.AlertInvites.CountAsync()).Should().Be(1, "an invite is deleted with its channel's row");
    }

    /// <summary>Each channel's id and row version, which any write of the row changes.</summary>
    private async Task<List<string>> ChannelVersionsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.Database
            .SqlQuery<string>($"SELECT id::text || ':' || xmin::text || ':' || ctid::text AS \"Value\" FROM alert_rule_channels ORDER BY sort_order")
            .ToListAsync();
    }

    [NativeFact]
    public async Task A_rule_that_reads_a_rule_that_is_gone_is_not_turned_on_and_can_be_turned_off()
    {
        var (controller, tenant) = await CreateAsync();
        var gone = Guid.CreateVersion7();
        var rule = await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(gone), enabled: false);

        ShouldNameTheMissingRule((await controller.SetRuleEnabled(rule, new() { Enabled = true }, CancellationToken.None)).Result);
        ShouldNameTheMissingRule((await controller.UpdateRule(
            rule, Request(AlertConditionType.AlertState, Reads(gone)), CancellationToken.None)).Result);
        (await EnabledAsync(tenant, rule)).Should().BeFalse();

        var on = await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(gone));
        (await controller.UpdateRule(
            on, Request(AlertConditionType.AlertState, Reads(gone), enabled: false), CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();
        (await EnabledAsync(tenant, on)).Should().BeFalse();
        var toggled = await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(gone));
        (await controller.SetRuleEnabled(toggled, new() { Enabled = false }, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await EnabledAsync(tenant, toggled)).Should().BeFalse();
    }

    [NativeFact]
    public async Task A_rule_that_reads_a_rule_that_is_gone_is_created_only_turned_off()
    {
        var (controller, tenant) = await CreateAsync();
        CreateAlertRuleRequest New(bool enabled) => new()
        {
            Name = "Chained",
            ConditionType = AlertConditionType.AlertState,
            ConditionParams = JsonSerializer.Deserialize<JsonElement>(Reads(Guid.CreateVersion7())),
            IsEnabled = enabled,
        };

        ShouldNameTheMissingRule((await controller.CreateRule(New(enabled: true), CancellationToken.None)).Result);
        await using (var db = Context(tenant))
            (await db.AlertRules.CountAsync()).Should().Be(0);

        (await controller.CreateRule(New(enabled: false), CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [NativeFact]
    public async Task A_rule_that_reads_one_that_is_only_turned_off_is_saved_and_turned_on()
    {
        var (controller, tenant) = await CreateAsync();
        var target = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, enabled: false);
        var rule = await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(target), enabled: false);

        (await controller.SetRuleEnabled(rule, new() { Enabled = true }, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.UpdateRule(
            rule, Request(AlertConditionType.AlertState, Reads(target)), CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();

        (await EnabledAsync(tenant, rule)).Should().BeTrue();
    }

    [NativeFact]
    public async Task The_rule_list_names_the_leaf_that_reads_a_rule_that_is_gone_and_only_that_one()
    {
        var (controller, tenant) = await CreateAsync();
        var target = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, enabled: false);
        await SeedRuleAsync(tenant, AlertConditionType.Composite,
            $$"""{"schema_version":2,"operator":"and","conditions":[{"type":"alert_state","alert_state":{{Reads(target).Replace("\"schema_version\":2,", "")}}},{"type":"alert_state","alert_state":{{Reads(Guid.CreateVersion7()).Replace("\"schema_version\":2,", "")}}}]}""");

        var listed = (await controller.GetRules(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<List<AlertRuleResponse>>().Subject;

        listed.SelectMany(r => r.ConditionIssues).Should().ContainSingle()
            .Which.Should().Match<RustValidationIssue>(i => i.Reason == "not_found" && i.Path.Contains("[1]"));
    }

    [NativeFact]
    public async Task A_low_rule_that_reads_a_rule_that_is_gone_does_not_cover_lows()
    {
        var (controller, tenant) = await CreateAsync();
        var webhook = new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null);
        var low = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, channels: webhook);
        await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(Guid.CreateVersion7()), channels: webhook);

        var listed = (await controller.GetRules(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<List<AlertRuleResponse>>().Subject;

        listed.Where(r => r.CoversLow).Select(r => r.Id).Should().Equal(low);
    }

    /// <summary>
    /// Runs <paramref name="write"/> in a transaction that holds the relation lock, starts
    /// <paramref name="request"/> before it commits, and reports what the request answered after it.
    /// </summary>
    private async Task<T> AfterAsync<T>(Guid tenant, Func<AlertRuleRepository, Task> write, Func<Task<T>> request)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(Contexts(tenant), CancellationToken.None);
        Task<T>? started = null;
        await unit.CommitAsync(async token =>
        {
            var rules = new AlertRuleRepository(unit, TimeProvider.System);
            await rules.LockRelationsAsync(token);
            await write(rules);
            await unit.Context.SaveChangesAsync(token);
            started = Task.Run(request, token);
            (await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(1), token)))
                .Should().NotBe(started, "the request waits for the relation lock");
        });
        return await started!;
    }

    [NativeFact]
    public async Task A_delete_that_meets_a_save_which_adds_a_reference_to_the_rule_is_refused()
    {
        var (controller, tenant) = await CreateAsync();
        var target = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);
        var reader = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);

        var result = await AfterAsync(
            tenant,
            rules => rules.SetManagedFieldsAsync(
                reader, new AlertRuleManagedFields(ConditionType: AlertConditionType.AlertState, ConditionParams: Reads(target)), default),
            () => controller.DeleteRule(target, CancellationToken.None));

        result.Should().BeOfType<ConflictObjectResult>();
        (await EnabledAsync(tenant, target)).Should().BeTrue();
    }

    [NativeFact]
    public async Task A_rule_turned_on_while_the_rule_it_reads_is_deleted_is_refused()
    {
        var (controller, tenant) = await CreateAsync();
        var target = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);
        var reader = await SeedRuleAsync(tenant, AlertConditionType.AlertState, Reads(target), enabled: false);

        var result = await AfterAsync(
            tenant,
            rules => rules.DeleteAsync(target, default),
            () => controller.SetRuleEnabled(reader, new() { Enabled = true }, CancellationToken.None));

        ShouldNameTheMissingRule(result.Result);
        (await EnabledAsync(tenant, reader)).Should().BeFalse();
    }

    [NativeTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_switch_whose_commit_lands_but_reports_failure_leaves_the_state_asked_for(bool enabled, bool byToggle)
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var (controller, tenant) = await CreateAsync(fault);
        var rule = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body, enabled);

#pragma warning disable CS0618
        var answer = byToggle
            ? await controller.ToggleRule(rule, CancellationToken.None)
            : await controller.SetRuleEnabled(rule, new() { Enabled = !enabled }, CancellationToken.None);
#pragma warning restore CS0618
        answer.Result.Should().BeOfType<OkObjectResult>();

        fault.Fired.Should().BeTrue();
        (await EnabledAsync(tenant, rule)).Should().Be(!enabled);
    }

    [NativeFact]
    public async Task A_delete_whose_commit_lands_but_reports_failure_is_answered_as_done()
    {
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var (controller, tenant) = await CreateAsync(fault);
        var rule = await SeedRuleAsync(tenant, AlertConditionType.Threshold, Body);

        (await controller.DeleteRule(rule, CancellationToken.None)).Should().BeOfType<NoContentResult>();

        fault.Fired.Should().BeTrue();
        (await EnabledAsync(tenant, rule)).Should().BeNull();
    }

    [NativeFact]
    public async Task A_deleted_rule_is_gone_with_its_channels()
    {
        var (controller, tenant) = await CreateAsync();
        var rule = await SeedRuleAsync(
            tenant, AlertConditionType.Threshold, Body, channels: new AlertRuleChannelWrite(ChannelType.Webhook, "https://a.example", null, null, null));

        (await controller.DeleteRule(rule, CancellationToken.None)).Should().BeOfType<NoContentResult>();

        (await EnabledAsync(tenant, rule)).Should().BeNull();
        (await ChannelVersionsAsync(tenant)).Should().BeEmpty();
    }
}
