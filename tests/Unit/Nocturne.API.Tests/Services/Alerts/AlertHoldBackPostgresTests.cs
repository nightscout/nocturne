using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Tests.Services.Alerts.Engines;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// On PostgreSQL under the runtime role, what the backend records of a rule that waits on another alert
/// (docs/alerts/engine-semantics.md §7.1): "Backup" is low, unless "Low" or "Fall" fires.
/// </summary>
[Trait("Category", "Integration")]
public class AlertHoldBackPostgresTests(AlertHoldBackPostgresTests.Database database)
    : IClassFixture<AlertHoldBackPostgresTests.Database>
{
    private static readonly DateTime Start = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("alert_hold_backs");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRepository Repository(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    private sealed record Setup(Guid Tenant, AlertRuleSnapshot Backup, Guid Low, Guid Fall);

    private async Task<Setup> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"held-back-{tenant:N}", "held-back-test");
        }

        var (low, fall, backup) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        const string below = """{"schema_version":2,"operator":"<","value":70}""";
        static string Unless(Guid rule) =>
            $$$$$"""{"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"{{{{{rule}}}}}","state":"firing"}}}}""";
        var body = $$$"""
            {"schema_version":2,"operator":"and","conditions":[
              {"type":"threshold","threshold":{"operator":"<","value":70}}, {{{Unless(low)}}}, {{{Unless(fall)}}} ]}
            """;
        await using (var db = Context(tenant))
        {
            db.AlertRules.AddRange(
                Rule(low, "Low", AlertConditionType.Threshold, below),
                Rule(fall, "Fall", AlertConditionType.Threshold, below),
                Rule(backup, "Backup", AlertConditionType.Composite, body));
            await db.SaveChangesAsync();
        }
        return new Setup(
            tenant,
            new AlertRuleSnapshot(
                backup, tenant, "Backup", AlertConditionType.Composite, body, AlertRuleSeverity.Critical, "{}", 0,
                AutoResolveEnabled: false, AutoResolveParams: null),
            low, fall);

        AlertRuleEntity Rule(Guid id, string name, AlertConditionType type, string conditions) => new()
        {
            Id = id,
            TenantId = tenant,
            Name = name,
            ConditionType = type,
            ConditionParams = conditions,
            Severity = AlertRuleSeverity.Critical,
            IsEnabled = true,
            CreatedAt = Start,
            UpdatedAt = Start,
        };
    }

    private async Task<ExcursionTransitionType> EvaluateAsync(Setup setup, int minute, decimal mgdl, params Guid[] firing)
    {
        var at = Start.AddMinutes(minute);
        var time = new ManualTimeProvider();
        time.SetUtcNow(at);
        await using var unit = DbUnitOfWork.Own(Context(setup.Tenant));
        var evaluation = await EngineTestHarness.BuildRustEngine(time, new AlertTrackerRepository(unit)).EvaluateRuleAsync(
            setup.Backup,
            new SensorContext
            {
                LatestValue = mgdl,
                LatestTimestamp = at,
                LastReadingAt = at,
                TrendRate = null,
                ActiveAlerts = firing.ToDictionary(id => id, _ => new ActiveAlertSnapshot("firing", Start, null)),
            },
            new AlertEngineOptions(),
            CancellationToken.None);
        return evaluation.Transition.Type;
    }

    private async Task<List<(string By, int From, int? To)>> StoredAsync(Setup setup)
    {
        await using var db = Context(setup.Tenant);
        var rows = await db.AlertHoldBacks.AsNoTracking().OrderBy(h => h.StartedAt).ThenBy(h => h.HeldBackByName).ToListAsync();
        rows.Should().OnlyContain(h => h.AlertRuleId == setup.Backup.Id);
        return rows.Select(h => (h.HeldBackByName, Minute(h.StartedAt), h.EndedAt is { } end ? Minute(end) : (int?)null)).ToList();

        static int Minute(DateTime at) => (int)(at - Start).TotalMinutes;
    }

    [NativeFact]
    public async Task Each_alert_that_holds_the_rule_back_is_recorded_from_when_to_when()
    {
        var setup = await SeedAsync();

        await EvaluateAsync(setup, 0, 100, setup.Low);
        (await StoredAsync(setup)).Should().BeEmpty("the glucose keeps the rule from alerting");

        await EvaluateAsync(setup, 5, 60, setup.Low);
        await EvaluateAsync(setup, 10, 60, setup.Low);
        await EvaluateAsync(setup, 15, 60, setup.Low, setup.Fall);
        await EvaluateAsync(setup, 20, 60, setup.Fall);
        (await StoredAsync(setup)).Should().Equal(("Low", 5, 20), ("Fall", 15, null));

        (await EvaluateAsync(setup, 25, 60)).Should().Be(ExcursionTransitionType.ExcursionOpened);
        (await StoredAsync(setup)).Should().Equal(("Low", 5, 20), ("Fall", 15, 25));
    }

    [NativeFact]
    public async Task A_period_ends_when_the_glucose_is_fine_and_the_next_is_a_new_one()
    {
        var setup = await SeedAsync();

        await EvaluateAsync(setup, 0, 60, setup.Low);
        await EvaluateAsync(setup, 5, 100, setup.Low);
        await EvaluateAsync(setup, 10, 60, setup.Low);

        (await StoredAsync(setup)).Should().Equal(("Low", 0, 5), ("Low", 10, null));
    }

    [NativeFact]
    public async Task What_holds_a_rule_back_now_is_read_with_the_present_name_of_the_other_rule()
    {
        var setup = await SeedAsync();
        await EvaluateAsync(setup, 0, 60, setup.Low);
        await using (var db = Context(setup.Tenant))
            await db.AlertRules.Where(r => r.Id == setup.Low).ExecuteUpdateAsync(s => s.SetProperty(r => r.Name, "Low at night"));

        var holdBacks = await Repository(setup.Tenant).GetHoldBacksAsync(CancellationToken.None);

        holdBacks.Should().ContainSingle();
        holdBacks[setup.Backup.Id].Should().Equal(new AlertHoldBack(setup.Low, "Low at night", Start));

        await EvaluateAsync(setup, 5, 100, setup.Low);
        (await Repository(setup.Tenant).GetHoldBacksAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [NativeFact]
    public async Task Only_the_periods_of_the_given_rules_are_ended()
    {
        var setup = await SeedAsync();
        await EvaluateAsync(setup, 0, 60, setup.Low);

        await Repository(setup.Tenant).EndHoldBacksAsync([setup.Low], Start.AddMinutes(30), CancellationToken.None);
        (await StoredAsync(setup)).Should().Equal(("Low", 0, null));

        await Repository(setup.Tenant).EndHoldBacksAsync([setup.Backup.Id], Start.AddMinutes(30), CancellationToken.None);
        (await StoredAsync(setup)).Should().Equal(("Low", 0, 30));
    }

    [NativeFact]
    public async Task A_period_ended_since_the_rule_was_read_is_not_ended_again()
    {
        var setup = await SeedAsync();
        await EvaluateAsync(setup, 0, 60, setup.Low);
        await using var unit = DbUnitOfWork.Own(Context(setup.Tenant));
        await Repository(setup.Tenant).EndHoldBacksAsync([setup.Backup.Id], Start.AddMinutes(5), CancellationToken.None);

        await new AlertTrackerRepository(unit)
            .RecordHoldBacksAsync(setup.Backup.Id, [setup.Fall], Start.AddMinutes(10), CancellationToken.None);

        (await StoredAsync(setup)).Should().Equal(("Low", 0, 5), ("Fall", 10, null));
    }

    [NativeFact]
    public async Task The_history_lists_the_newest_period_first_with_one_that_lasts_and_no_other_tenants()
    {
        var setup = await SeedAsync();
        var other = await SeedAsync();
        await EvaluateAsync(other, 0, 60, other.Low);
        (await StoredAsync(other)).Should().Equal(("Low", 0, null));
        await EvaluateAsync(setup, 0, 60, setup.Low);
        await EvaluateAsync(setup, 5, 60, setup.Fall);

        var first = await HistoryAsync(setup, page: 1);
        var second = await HistoryAsync(setup, page: 2);

        (first.TotalCount, first.TotalPages).Should().Be((2, 2));
        first.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            AlertRuleId = setup.Backup.Id,
            RuleName = "Backup",
            HeldBackById = setup.Fall,
            HeldBackByName = "Fall",
            StartedAt = Start.AddMinutes(5),
            EndedAt = (DateTime?)null,
        });
        second.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            HeldBackByName = "Low",
            StartedAt = Start,
            EndedAt = (DateTime?)Start.AddMinutes(5),
        });
        (await HistoryAsync(setup, page: 1, rule: setup.Low)).TotalCount.Should().Be(0);
    }

    private async Task<AlertHoldBackHistoryResponse> HistoryAsync(Setup setup, int page, Guid? rule = null)
    {
        var controller = new AlertsController(
            new SuppliedContextFactory(() => Context(setup.Tenant)),
            Mock.Of<IAlertAcknowledgementService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IAlertSnoozeService>(),
            SettableTenantAccessor.Resolved(setup.Tenant),
            NullLogger<AlertsController>.Instance,
            TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var result = await controller.GetHoldBacks(Repository(setup.Tenant), page, pageSize: 1, rule, CancellationToken.None);
        return result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AlertHoldBackHistoryResponse>().Subject;
    }
}
