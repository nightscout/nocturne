using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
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

    [Fact]
    public async Task An_alarm_that_is_over_or_does_not_exist_takes_no_receipt_though_another_is_open()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_receipts_{Guid.NewGuid()}").Options;
        var (open, over) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = new NocturneDbContext(options) { TenantId = Tenant })
        {
            foreach (var (id, endedAt) in new[] { (open, (DateTime?)null), (over, (DateTime?)Now.AddMinutes(-1)) })
                db.AlertExcursions.Add(new AlertExcursionEntity
                {
                    Id = id, TenantId = Tenant, AlertRuleId = Guid.CreateVersion7(),
                    StartedAt = Now.AddMinutes(-5), EndedAt = endedAt,
                });
            await db.SaveChangesAsync();
        }
        var contexts = TestDbContextFactory.ForOptions(options, Tenant);
        var service = new AlertReceiptService(
            contexts, new OAuthGrantRepository(contexts), new FakeTimeProvider(new DateTimeOffset(Now)));
        var member = new AlertActor(AlertActorKind.Member, Guid.CreateVersion7());

        (await service.RecordAsync(over, member, CancellationToken.None)).Should().BeFalse();
        (await service.RecordAsync(Guid.CreateVersion7(), member, CancellationToken.None)).Should().BeFalse();

        await using var read = new NocturneDbContext(options) { TenantId = Tenant };
        (await read.AlertExcursionReceipts.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_receipt_from_a_members_TV_is_the_TVs_and_not_the_members()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_receipts_{Guid.NewGuid()}").Options;
        var (excursion, owner, grant) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = new NocturneDbContext(options) { TenantId = Tenant })
        {
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursion, TenantId = Tenant, AlertRuleId = Guid.CreateVersion7(), StartedAt = Now.AddMinutes(-5),
            });
            db.ClientDevices.Add(new ClientDeviceEntity
            {
                Id = Guid.CreateVersion7(), TenantId = Tenant, SubjectId = owner, InstallId = "tv-1", Kind = DeviceKinds.Tv,
                GrantId = grant, Label = "Living room",
            });
            await db.SaveChangesAsync();
        }
        var contexts = new TestNocturneDbContextFactory(new NocturneDbContext(options) { TenantId = Tenant }.ActingAs(
            new TestAuditActor { SubjectId = owner, AuthType = "OAuthAccessToken", TokenId = grant }));
        var service = new AlertReceiptService(
            contexts, new OAuthGrantRepository(contexts), new FakeTimeProvider(new DateTimeOffset(Now)));

        await service.RecordAsync(excursion, new AlertActor(AlertActorKind.Member, owner), CancellationToken.None);

        await using var read = new NocturneDbContext(options) { TenantId = Tenant };
        (await read.AlertExcursionReceipts.SingleAsync()).Should().Match<AlertExcursionReceiptEntity>(r =>
            r.ActorKind == AlertActorKind.App && r.ActorId == grant && r.ActorLabel == "Living room");
    }

    /// <summary>A guest has no account to name them, so the owner reads the name they gave the link.</summary>
    [Fact]
    public async Task A_guests_receipt_carries_the_label_of_their_link()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_receipts_{Guid.NewGuid()}").Options;
        var (excursion, link) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = new NocturneDbContext(options) { TenantId = Tenant })
        {
            db.AlertExcursions.Add(new AlertExcursionEntity
            {
                Id = excursion, TenantId = Tenant, AlertRuleId = Guid.CreateVersion7(), StartedAt = Now.AddMinutes(-5),
            });
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = link, TenantId = Tenant, SubjectId = Guid.CreateVersion7(), GrantType = "guest", Label = "Babysitter",
            });
            await db.SaveChangesAsync();
        }
        var contexts = TestDbContextFactory.ForOptions(options, Tenant);
        var service = new AlertReceiptService(
            contexts, new OAuthGrantRepository(contexts), new FakeTimeProvider(new DateTimeOffset(Now)));

        await service.RecordAsync(excursion, new AlertActor(AlertActorKind.Guest, link), CancellationToken.None);

        await using var read = new NocturneDbContext(options) { TenantId = Tenant };
        (await read.AlertExcursionReceipts.SingleAsync()).ActorLabel.Should().Be("Babysitter");
    }
}
