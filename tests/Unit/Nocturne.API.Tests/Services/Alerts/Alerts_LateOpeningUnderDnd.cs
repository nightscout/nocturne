// Target project: tests/Unit/Nocturne.API.Tests/Nocturne.API.Tests.csproj (drop in Services/Alerts/). Filter: FullyQualifiedName~LateOpeningUnderDndPostgresTests
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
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
/// A process stops after it stored the delivery rows of an opening and before it sent one. Do Not Disturb begins
/// before the sweep runs the opening again. The alert must still be sent: now, or once Do Not Disturb ends.
/// </summary>
[Trait("Category", "Integration")]
public class LateOpeningUnderDndPostgresTests(LateOpeningUnderDndPostgresTests.Database database)
    : IClassFixture<LateOpeningUnderDndPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("late_opening_dnd");

    private static readonly DateTime Opened = new(2026, 11, 22, 21, 59, 30, DateTimeKind.Utc);
    private static readonly DateTime Late = Opened.AddMinutes(2).AddSeconds(1);

    [Theory]
    [InlineData(false)] // control: died before its rows, is marked as held back, and is sent when the scope ends
    [InlineData(true)] // died after its rows
    public async Task An_opening_that_died_unsent_is_not_lost_when_Do_Not_Disturb_begins_before_its_late_run(bool rowsStored)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"late-{tenant:N}", "late-test");
        }

        NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, tenant);
        var ruleId = Guid.CreateVersion7();
        var excursion = Guid.CreateVersion7();
        var instance = Guid.CreateVersion7();
        await using (var db = Context())
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId, TenantId = tenant, Name = "Low", ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""", Severity = AlertRuleSeverity.Warning,
                ScopeClass = RuleScopeClass.Low, IsEnabled = true, CreatedAt = Opened, UpdatedAt = Opened,
            });
            await db.SaveChangesAsync();
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursion, TenantId = tenant, AlertRuleId = ruleId, StartedAt = Opened, OpenedOwedAt = Late,
            });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = instance, TenantId = tenant, AlertExcursionId = excursion, Status = "triggered", TriggeredAt = Opened,
            });
            if (rowsStored)
                db.AlertDeliveries.Add(new AlertDeliveryEntity
                {
                    Id = Guid.CreateVersion7(), TenantId = tenant, AlertInstanceId = instance, ChannelType = ChannelType.InApp,
                    Destination = Guid.NewGuid().ToString(), Payload = "{}", Status = "pending", CreatedAt = Opened,
                });
            await db.SaveChangesAsync();
        }

        var repository = new AlertRepository(new SuppliedContextFactory(Context));
        var rules = new Mock<IAlertRuleRepository>();
        rules.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
        var deliveries = new Mock<IAlertDeliveryService>();
        var handler = new ExcursionOpenedHandler(
            repository, rules.Object, deliveries.Object, Mock.Of<IAlertAcknowledgementService>(),
            Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IAlertSupersessionCheck>(), new FakeTimeProvider(Late),
            NullLogger<ExcursionOpenedHandler>.Instance);
        var rule = new AlertRuleSnapshot(
            ruleId, tenant, "Low", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            AlertRuleSeverity.Warning, "{}", 0, false, null, ScopeClass: RuleScopeClass.Low);

        await handler.HandleOpenedAsync(
            rule, excursion, Late,
            new SensorContext
            {
                LatestValue = 62, LatestTimestamp = Late, TrendRate = null, LastReadingAt = Late,
                ActiveDndScopes = new HashSet<DndScope> { DndScope.All },
            },
            tenant, late: true, metBy: [], callerCloses: false, CancellationToken.None);

        var sentNow = deliveries.Invocations.Any(i => i.Method.Name == nameof(IAlertDeliveryService.DispatchAsync));
        var heldBack = (await repository.GetMutedAlertsAsync(CancellationToken.None)).Any(m => m.ExcursionId == excursion);
        bool stillOwed;
        await using (var db = Context())
            stillOwed = (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == excursion)).OpenedOwedAt is not null;

        (sentNow || heldBack || stillOwed).Should().BeTrue(
            "nobody received the alert, so it is sent now, is held back until Do Not Disturb ends, or stays owed");
    }
}
