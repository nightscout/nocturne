using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertReceiptServiceTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

    /// <summary>The list of who saw an alarm names everyone who did, each at the first time.</summary>
    [Fact]
    public async Task Each_viewer_of_each_alarm_has_one_receipt_that_keeps_the_first_time()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_receipts_{Guid.NewGuid()}").Options;
        var (low, urgentLow) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = new NocturneDbContext(options) { TenantId = Tenant })
        {
            foreach (var excursion in new[] { low, urgentLow })
                db.AlertExcursions.Add(new AlertExcursionEntity
                {
                    Id = excursion, TenantId = Tenant, AlertRuleId = Guid.CreateVersion7(), StartedAt = Now.AddMinutes(-5),
                });
            await db.SaveChangesAsync();
        }
        var contexts = TestDbContextFactory.ForOptions(options, Tenant);
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var service = new AlertReceiptService(contexts, new OAuthGrantRepository(contexts), clock);
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        foreach (var (excursion, member) in new[] { (low, first), (low, second), (urgentLow, first), (low, first) })
        {
            (await service.RecordAsync(excursion, new AlertActor(AlertActorKind.Member, member), CancellationToken.None))
                .Should().BeTrue();
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        await using var read = new NocturneDbContext(options) { TenantId = Tenant };
        (await read.AlertExcursionReceipts.ToListAsync()).Select(r => (r.AlertExcursionId, r.ActorId, r.SeenAt))
            .Should().BeEquivalentTo(
            [
                (low, first, Now),
                (low, second, Now.AddMinutes(1)),
                (urgentLow, first, Now.AddMinutes(2)),
            ]);
    }
}
