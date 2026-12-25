using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// An edit of a rule's conditions or enablement saves the rule and clears its re-arm hold
/// (docs/alerts/engine-semantics.md §6.3) in one transaction, on PostgreSQL under the runtime role
/// and Row Level Security, so a failure of either leaves both as they were.
/// </summary>
[Trait("Category", "Integration")]
public class AlertRulesControllerRearmPostgresTests(AlertRulesControllerRearmPostgresTests.Database database)
    : IClassFixture<AlertRulesControllerRearmPostgresTests.Database>
{
    private const string Body = """{"schema_version":2,"operator":"<","value":70}""";
    private const string EditedBody = """{"schema_version":2,"operator":"<","value":60}""";
    private const string Resolve = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":80}}""";
    private const string Sustained = """{"schema_version":2,"type":"sustained","sustained":{"minutes":5,"child":{"type":"threshold","threshold":{"operator":">","value":90}}}}""";
    private const string Rising = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":120}}""";

    public sealed class Database() : MigratedDatabase("alert_rule_rearm");

    /// <summary>Fails the first statement writing <see cref="Table"/>, or the commit, once armed.</summary>
    private sealed class Failure : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public string? Table { get; set; }
        public bool Commit { get; set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Table is not null && command.CommandText.Contains($"UPDATE {Table} "))
                throw new InvalidOperationException($"injected failure writing {Table}");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Table is not null && command.CommandText.Contains($"UPDATE {Table} "))
                throw new InvalidOperationException($"injected failure writing {Table}");
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            Commit
                ? throw new InvalidOperationException("injected commit failure")
                : ValueTask.FromResult(result);
    }

    private NocturneDbContext Context(Guid tenant, Failure failure) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.RetryingBriefly, interceptors: [failure]);

    private async Task<(AlertRulesController Controller, Guid Tenant, Guid Rule, Failure Failure)> CreateAsync(
        string clientConfiguration = "{}")
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"rearm-{tenant:N}", "rearm-test");
        }

        var failure = new Failure();
        var rule = Guid.CreateVersion7();
        await using (var seed = Context(tenant, failure))
        {
            seed.AlertRules.Add(new AlertRuleEntity
            {
                Id = rule,
                TenantId = tenant,
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = Body,
                ClientConfiguration = clientConfiguration,
                Severity = AlertRuleSeverity.Warning,
                IsEnabled = true,
                AutoResolveEnabled = true,
                AutoResolveParams = Resolve,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seed.AlertTrackerState.Add(new AlertTrackerStateEntity
            {
                AlertRuleId = rule,
                TenantId = tenant,
                State = "idle",
                AwaitingRearm = true,
                UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(
                It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            new SuppliedContextFactory(() => Context(tenant, failure)),
            new TenantMembershipRepository(new SuppliedContextFactory(() => Context(tenant, failure)), AccountLinkRoutes.Off),
            new SubjectRepository(new SuppliedContextFactory(() => Context(tenant, failure)), AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(new SuppliedContextFactory(() => Context(tenant, failure))),
            new AlertRuleRepository(new SuppliedContextFactory(() => Context(tenant, failure)), TimeProvider.System),
            new DndWindowRepository(new SuppliedContextFactory(() => Context(tenant, failure)), TimeProvider.System),
            SettableTenantAccessor.Resolved(tenant),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator.Object,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System);
        return (controller, tenant, rule, failure);
    }

    private static UpdateAlertRuleRequest EditedConditions() => new()
    {
        Name = "Low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = JsonSerializer.Deserialize<JsonElement>(EditedBody),
        IsEnabled = true,
        AutoResolveEnabled = true,
        AutoResolveParams = JsonSerializer.Deserialize<JsonElement>(Resolve),
    };

    private async Task<(int Threshold, bool Enabled, bool AwaitingRearm)> StoredAsync(Guid tenant, Guid rule)
    {
        await using var db = Context(tenant, new Failure());
        var stored = await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);
        var state = await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == rule);
        var threshold = JsonDocument.Parse(stored.ConditionParams).RootElement.GetProperty("value").GetInt32();
        return (threshold, stored.IsEnabled, state.AwaitingRearm);
    }

    [Fact]
    public async Task An_edit_saves_the_rule_and_clears_the_hold()
    {
        var (controller, tenant, rule, _) = await CreateAsync();

        await controller.UpdateRule(rule, EditedConditions(), CancellationToken.None);

        (await StoredAsync(tenant, rule)).Should().Be((60, true, false));
    }

    /// <summary>
    /// The evaluation decided on the old conditions, in another process, so only the transition lock is
    /// shared. A save that did not wait would leave the edited rule quiet under that hold.
    /// </summary>
    [Fact]
    public async Task An_edit_waits_for_an_evaluation_in_progress_and_clears_the_hold_it_sets()
    {
        var (controller, tenant, rule, _) = await CreateAsync();
        var evaluating = new AlertTrackerRepository(new SuppliedContextFactory(() => Context(tenant, new Failure())));

        Task? save = null;
        await evaluating.ExecuteInTransactionAsync(async (tracker, ct) =>
        {
            await tracker.LockRuleAsync(rule, ct);
            save = controller.UpdateRule(rule, EditedConditions(), CancellationToken.None);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, save);
            var state = (await tracker.GetTrackerStateAsync(rule, ct))!;
            state.AwaitingRearm = true;
            await tracker.UpsertTrackerStateAsync(state, ct);
            return true;
        });
        await save!;

        (await StoredAsync(tenant, rule)).Should().Be((60, true, false));
    }

    /// <summary>
    /// Read last-wins ignoring case, the request says 70, the stored value. The store re-orders
    /// the keys to <c>{"Value":70,"value":60,…}</c>, which the engines read as 60, so the edit is real.
    /// </summary>
    [Fact]
    public async Task An_edit_whose_names_differ_only_in_case_is_saved()
    {
        var (controller, tenant, rule, _) = await CreateAsync();
        var request = EditedConditions();
        request.ConditionParams = JsonSerializer.Deserialize<JsonElement>(
            """{"schema_version":2,"operator":"<","value":60,"Value":70}""");

        await controller.UpdateRule(rule, request, CancellationToken.None);

        (await StoredAsync(tenant, rule)).Should().Be((60, true, false));
    }

    [Fact]
    public async Task A_failure_clearing_the_hold_rolls_back_the_edit()
    {
        var (controller, tenant, rule, failure) = await CreateAsync();
        failure.Table = "alert_tracker_state";

        var act = () => controller.UpdateRule(rule, EditedConditions(), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(tenant, rule)).Should().Be((70, true, true));
    }

    [Fact]
    public async Task A_failure_clearing_the_hold_rolls_back_turning_the_rule_off()
    {
        var (controller, tenant, rule, failure) = await CreateAsync();
        failure.Table = "alert_tracker_state";

        var act = () => controller.SetRuleEnabled(rule, new() { Enabled = false }, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(tenant, rule)).Should().Be((70, true, true));
    }

    [Fact]
    public async Task A_failure_saving_the_rule_keeps_the_hold()
    {
        var (controller, tenant, rule, failure) = await CreateAsync();
        failure.Table = "alert_rules";

        var act = () => controller.UpdateRule(rule, EditedConditions(), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(tenant, rule)).Should().Be((70, true, true));
    }

    [Fact]
    public async Task A_save_that_fails_to_commit_rolls_back_the_clear()
    {
        var (controller, tenant, rule, failure) = await CreateAsync();
        failure.Commit = true;

        var act = () => controller.UpdateRule(rule, EditedConditions(), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await StoredAsync(tenant, rule)).Should().Be((70, true, true));
    }

    private static string Snooze(params string[] conditions) =>
        """{"snooze":{"smartSnooze":true,"conditions":[""" + string.Join(",", conditions) + "]}}";

    [NativeFact]
    public async Task An_edit_of_the_snooze_conditions_alone_prunes_their_timers_and_keeps_the_hold()
    {
        var (controller, tenant, rule, _) = await CreateAsync(Snooze(Sustained));
        await using (var seed = Context(tenant, new Failure()))
        {
            foreach (var path in new[] { "threshold", "snooze[0].sustained", "snooze[1].sustained" })
            {
                seed.AlertConditionTimers.Add(new AlertConditionTimerEntity
                {
                    TenantId = tenant,
                    AlertRuleId = rule,
                    ConditionPath = path,
                    FirstTrueAt = DateTime.UtcNow,
                });
            }
            await seed.SaveChangesAsync();
        }
        var request = EditedConditions();
        request.ConditionParams = JsonSerializer.Deserialize<JsonElement>(Body);
        request.ClientConfiguration = JsonSerializer.Deserialize<JsonElement>(Snooze(Rising, Sustained));

        await controller.UpdateRule(rule, request, CancellationToken.None);

        await using var db = Context(tenant, new Failure());
        (await db.AlertConditionTimers.AsNoTracking().Select(t => t.ConditionPath).ToListAsync())
            .Should().BeEquivalentTo("threshold", "snooze[1].sustained");
        (await StoredAsync(tenant, rule)).Should().Be((70, true, true));
    }

    [NativeTheory]
    [InlineData("""{"audio":{"enabled":true,"customSoundId":"custom-1"},"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""")]
    [InlineData("""{"audio":null,"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""")]
    [InlineData("""{"visual":{},"audio":{},"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""")]
    [InlineData("""{"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""")]
    public async Task A_save_stores_the_client_configuration_without_its_sound_settings(string sent)
    {
        var (controller, tenant, rule, _) = await CreateAsync();
        var request = EditedConditions();
        request.ClientConfiguration = JsonSerializer.Deserialize<JsonElement>(sent);

        await controller.UpdateRule(rule, request, CancellationToken.None);

        await using var db = Context(tenant, new Failure());
        var stored = JsonDocument.Parse(await db.AlertRules.AsNoTracking().Select(r => r.ClientConfiguration).SingleAsync());
        JsonElement.DeepEquals(
                stored.RootElement,
                JsonDocument.Parse("""{"visual":{"flashEnabled":true},"snooze":{"maxCount":5}}""").RootElement)
            .Should().BeTrue();
    }

    private const string CompositeBody =
        """{"schema_version":2,"operator":"and","conditions":[{"type":"threshold","threshold":{"operator":"<","value":70}}]}""";

    /// <summary>
    /// The editor sends back the stand-ins the rule was shown with, so the save changes nothing it
    /// can compare; it still stores members, and the rule, evaluated again, starts from no hold.
    /// </summary>
    [NativeTheory]
    [InlineData("condition_type", "threshold_low", "composite", "warning")]
    [InlineData("severity", "normal", "threshold", "critical")]
    [InlineData("scope_class", "sideways", "threshold", "warning")]
    public async Task A_save_from_the_editor_of_a_rule_holding_a_value_no_member_has_stores_members_and_clears_the_hold(
        string column, string unreadable, string conditionType, string severity)
    {
        var (controller, tenant, rule, _) = await CreateAsync();
        var body = conditionType == "composite" ? CompositeBody : Body;
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE alert_rules SET {column} = @value, condition_params = @body::jsonb WHERE id = '{rule}';
                """;
            cmd.Parameters.Add(new NpgsqlParameter("@value", unreadable));
            cmd.Parameters.Add(new NpgsqlParameter("@body", body));
            await cmd.ExecuteNonQueryAsync();
        }
        var shown = (AlertRuleResponse)((OkObjectResult)(await controller.GetRule(rule, CancellationToken.None)).Result!).Value!;
        shown.ReviewReasons.Should().Equal(column switch
        {
            "condition_type" => [AlertRuleReviewReasons.ConditionTypeUnrecognized],
            "severity" => [AlertRuleReviewReasons.SeverityUnrecognized],
            _ => Array.Empty<string>(),
        });

        var saved = await controller.UpdateRule(rule, new UpdateAlertRuleRequest
        {
            Name = shown.Name!,
            ConditionType = shown.ConditionType,
            ConditionParams = JsonSerializer.Deserialize<JsonElement>(body),
            Severity = shown.Severity,
            IsEnabled = true,
            AutoResolveEnabled = true,
            AutoResolveParams = JsonSerializer.Deserialize<JsonElement>(Resolve),
        }, CancellationToken.None);

        ((AlertRuleResponse)((OkObjectResult)saved.Result!).Value!).ReviewReasons.Should().BeEmpty();
        await using var db = Context(tenant, new Failure());
        (await db.Database
                .SqlQuery<string>($"SELECT condition_type || ',' || severity || ',' || scope_class AS \"Value\" FROM alert_rules WHERE id = {rule}")
                .SingleAsync())
            .Should().Be($"{conditionType},{severity},low", "the scope class is classified again, here as the stubbed classifier's low");
        (await db.AlertTrackerState.AsNoTracking().SingleAsync(s => s.AlertRuleId == rule)).AwaitingRearm
            .Should().BeFalse("the save made the rule evaluable, so it goes through the re-arm");
    }

    /// <summary>
    /// The save read the stop before the keep and writes it, so a keep that did not wait would be
    /// answered as done and leave the channel stopped.
    /// </summary>
    [Theory]
    [InlineData("1234567890123456789", true)]
    [InlineData("9876543210987654321", false)]
    public async Task Keeping_a_channel_waits_for_a_save_in_progress_and_claims_only_what_it_kept(
        string savedDestination, bool found)
    {
        var (controller, tenant, rule, _) = await CreateAsync();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Items = { ["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7(), TenantId = tenant } },
            },
        };
        var stopped = new AlertRuleChannelWrite(
            ChannelType.DiscordChannel, "1234567890123456789", null, DateTime.UtcNow.AddDays(-1), null);
        var contexts = new SuppliedContextFactory(() => Context(tenant, new Failure()));
        await new AlertRuleRepository(contexts, TimeProvider.System).AddChannelAsync(rule, stopped, CancellationToken.None);
        await using var db = Context(tenant, new Failure());
        var channel = (await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == rule)).Id;

        Task<ActionResult<AlertRuleResponse>>? keep = null;
        await using (var unit = await DbUnitOfWork.OpenAsync(contexts))
        {
            await unit.CommitAsync(async ct =>
            {
                var saving = new AlertRuleRepository(unit, TimeProvider.System);
                await saving.LockRelationsAsync(ct);
                await saving.ReplaceChannelsAsync(rule, [stopped with { Destination = savedDestination }], kept: null, ct);
                await unit.Context.SaveChangesAsync(ct);
                keep = controller.KeepChannel(rule, channel, CancellationToken.None);
                await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, keep);
            });
        }

        var answer = (await keep!).Result;
        if (found)
            answer.Should().BeOfType<OkObjectResult>();
        else
            answer.Should().BeOfType<NotFoundResult>();
        var stored = await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == rule);
        (stored.Id == channel).Should().Be(found);
        (stored.StopsAt is null).Should().Be(found, "a keep that is answered as done clears the stop the save wrote");
    }
}
