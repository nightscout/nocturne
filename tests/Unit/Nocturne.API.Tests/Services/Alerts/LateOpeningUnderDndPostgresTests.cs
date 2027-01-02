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
/// before the sweep runs the opening again. The alert must still be sent once Do Not Disturb ends.
/// </summary>
[Trait("Category", "Integration")]
public class LateOpeningUnderDndPostgresTests(LateOpeningUnderDndPostgresTests.Database database)
    : IClassFixture<LateOpeningUnderDndPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("late_opening_dnd");

    private static readonly DateTime Opened = new(2026, 11, 22, 21, 59, 30, DateTimeKind.Utc);
    private static readonly DateTime Late = Opened.AddMinutes(2).AddSeconds(1);

    /// <summary>A delivery row of the opening, as a run that died left it.</summary>
    public enum Left
    {
        None,
        Pending,
        PendingBesideDelivered,
        Delivered,
        Failed,
        PendingFallback,
        PendingOfAnEarlierSend,
    }

    [Theory]
    [InlineData(Left.None, true, false)]
    [InlineData(Left.Pending, false, true)]
    [InlineData(Left.PendingBesideDelivered, false, true)]
    [InlineData(Left.Delivered, false, false)]
    [InlineData(Left.Failed, false, false)]
    [InlineData(Left.PendingFallback, false, false)]
    [InlineData(Left.PendingOfAnEarlierSend, true, false)]
    public async Task An_opening_that_died_unsent_is_held_back_or_stays_owed_under_Do_Not_Disturb(
        Left left, bool heldBack, bool staysOwed)
    {
        var alert = await SeedAsync(left);

        await alert.RunLateAsync(Late, DndScope.All);

        alert.Sends.Should().Be(0);
        (await alert.Repository.GetMutedAlertsAsync(CancellationToken.None)).Any(m => m.ExcursionId == alert.Excursion)
            .Should().Be(heldBack);
        (await alert.OwedAtAsync()).Should().Be(staysOwed ? Late : null);
    }

    [Fact]
    public async Task An_opening_that_stayed_owed_is_sent_once_Do_Not_Disturb_ends()
    {
        var alert = await SeedAsync(Left.Pending);
        await alert.RunLateAsync(Late, DndScope.All);

        await alert.RunLateAsync(Late, scope: null);

        alert.Sends.Should().Be(1);
        (await alert.OwedAtAsync()).Should().BeNull();
    }

    private async Task<Alert> SeedAsync(Left left)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"late-{tenant:N}", "late-test");
        }

        var alert = new Alert(() => TestContexts.Context(database.AppConnectionString, tenant), tenant);
        await using var db = alert.Context();
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = alert.Rule.Id, TenantId = tenant, Name = "Low", ConditionType = AlertConditionType.Threshold,
            ConditionParams = alert.Rule.ConditionParams, Severity = AlertRuleSeverity.Warning,
            ScopeClass = RuleScopeClass.Low, IsEnabled = true, CreatedAt = Opened, UpdatedAt = Opened,
        });
        await db.SaveChangesAsync();
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = alert.Excursion, TenantId = tenant, AlertRuleId = alert.Rule.Id, StartedAt = Opened, OpenedOwedAt = Late,
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = alert.Instance, TenantId = tenant, AlertExcursionId = alert.Excursion, Status = "triggered", TriggeredAt = Opened,
            RenotifiedAt = left is Left.PendingOfAnEarlierSend ? Opened.AddMinutes(1) : null,
        });
        string[] statuses = left switch
        {
            Left.None => [],
            Left.PendingBesideDelivered => ["delivered", "pending"],
            Left.Delivered => ["delivered"],
            Left.Failed or Left.PendingFallback => ["failed"],
            _ => ["pending"],
        };
        var rows = statuses.Select(status => Row(status)).ToList();
        if (left is Left.PendingFallback)
            rows.Add(Row("pending", fallbackFor: rows[0].Id));
        db.AlertDeliveries.AddRange(rows);
        await db.SaveChangesAsync();
        return alert;

        AlertDeliveryEntity Row(string status, Guid? fallbackFor = null) => new()
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, AlertInstanceId = alert.Instance, ChannelType = ChannelType.InApp,
            Destination = Guid.NewGuid().ToString(), Payload = "{}", Status = status, CreatedAt = Opened,
            FallbackForDeliveryId = fallbackFor,
        };
    }

    private sealed class Alert(Func<NocturneDbContext> context, Guid tenant)
    {
        private readonly Mock<IAlertDeliveryService> _deliveries = new();

        public NocturneDbContext Context() => context();

        public Guid Excursion { get; } = Guid.CreateVersion7();

        public Guid Instance { get; } = Guid.CreateVersion7();

        public AlertRuleSnapshot Rule { get; } = new(
            Guid.CreateVersion7(), tenant, "Low", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            AlertRuleSeverity.Warning, "{}", 0, false, null, ScopeClass: RuleScopeClass.Low);

        public AlertRepository Repository { get; } = new(new SuppliedContextFactory(context));

        public int Sends => _deliveries.Invocations.Count(i => i.Method.Name == nameof(IAlertDeliveryService.DispatchAsync));

        public async Task<DateTime?> OwedAtAsync()
        {
            await using var db = context();
            return (await db.AlertExcursions.AsNoTracking().SingleAsync(e => e.Id == Excursion)).OpenedOwedAt;
        }

        public Task RunLateAsync(DateTime owedAt, DndScope? scope)
        {
            var rules = new Mock<IAlertRuleRepository>();
            rules.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
            var handler = new ExcursionOpenedHandler(
                Repository, rules.Object, _deliveries.Object, Mock.Of<IAlertAcknowledgementService>(),
                Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IAlertSupersessionCheck>(), new FakeTimeProvider(Late),
                NullLogger<ExcursionOpenedHandler>.Instance);
            return handler.HandleOpenedAsync(
                Rule, Excursion, owedAt,
                new SensorContext
                {
                    LatestValue = 62, LatestTimestamp = Late, TrendRate = null, LastReadingAt = Late,
                    ActiveDndScopes = scope is { } active ? new HashSet<DndScope> { active } : [],
                },
                tenant, late: true, metBy: [], callerCloses: false, CancellationToken.None);
        }
    }
}
