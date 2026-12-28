using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Chat;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A member's mute of an excursion stops later escalation deliveries reaching that member, and only
/// that member.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceMuteTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly string _dbName = $"delivery_mutes_{Guid.NewGuid()}";
    private readonly Mock<IInAppNotificationService> _notifications = new();

    private NocturneDbContext NewContext()
    {
        var db = TestDbContextFactory.CreateInMemoryContext(_dbName);
        db.TenantId = Tenant;
        return db;
    }

    private AlertDeliveryService CreateService()
    {
        var factory = new Mock<IDbContextFactory<NocturneDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(NewContext);
        var services = new ServiceCollection()
            .AddSingleton(factory.Object.AsNocturneFactory())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ITenantMembershipRepository>(new TenantMembershipRepository(factory.Object.AsNocturneFactory(), AccountLinkRoutes.Off))
            .AddSingleton<ChatIdentityDirectoryService>()
            .AddSingleton(_notifications.Object)
            .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>))
            .AddSingleton<InAppProvider>()
            .BuildServiceProvider();
        return DeliveryServices.Build(
            factory.Object.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: services);
    }

    private static AlertPayload Payload(Guid excursionId) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent Low",
        Severity = AlertRuleSeverity.Critical,
        TenantId = Tenant,
        GlucoseValue = null,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Patient",
        ExcursionId = excursionId,
        InstanceId = Guid.NewGuid(),
        ActiveExcursionCount = 1,
    };

    private static void AddMembers(NocturneDbContext db, params Guid[] subjectIds)
    {
        foreach (var subjectId in subjectIds)
        {
            db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Member" });
            db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = subjectId, DirectPermissions = ["*"] });
        }
    }

    private static AlertRuleChannelSnapshot InApp(Guid subjectId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.InApp, subjectId.ToString(), null, 0);

    private static AlertRuleChannelSnapshot DiscordDm(string discordUserId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.DiscordDm, discordUserId, null, 0);

    private static ChatIdentityDirectoryEntry DiscordLink(string discordUserId, Guid subjectId) => new()
    {
        Id = Guid.NewGuid(),
        Platform = "discord",
        PlatformUserId = discordUserId,
        TenantId = Tenant,
        NocturneUserId = subjectId,
        Label = discordUserId,
        DisplayName = discordUserId,
    };

    [Fact]
    public async Task Escalation_skips_the_muted_members_in_app_delivery_and_still_reaches_everyone_else()
    {
        var excursionId = Guid.NewGuid();
        var muter = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            AddMembers(seed, muter, other);
            seed.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = muter, AlertExcursionId = excursionId,
            });
            await seed.SaveChangesAsync();
        }

        await CreateService().DispatchAsync(
            Guid.NewGuid(), [InApp(muter), InApp(other)], Payload(excursionId), CancellationToken.None);

        _notifications.Verify(NotificationFor(other), Times.Once);
        _notifications.Verify(NotificationFor(muter), Times.Never);
        await using var db = NewContext();
        (await db.AlertDeliveries.Select(d => d.Destination).ToListAsync())
            .Should().Equal(other.ToString());
    }

    [Fact]
    public async Task Escalation_skips_the_muted_members_linked_chat_dm_and_still_reaches_another_members()
    {
        const string mutersDiscord = "111111111111111111";
        const string othersDiscord = "222222222222222222";
        var excursionId = Guid.NewGuid();
        var muter = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            seed.Subjects.AddRange(
                new SubjectEntity { Id = muter, Name = "Muter" }, new SubjectEntity { Id = other, Name = "Other" });
            seed.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = muter, AlertExcursionId = excursionId,
            });
            seed.ChatIdentityDirectory.AddRange(
                DiscordLink(mutersDiscord, muter), DiscordLink(othersDiscord, other));
            await seed.SaveChangesAsync();
        }

        await CreateService().DispatchAsync(
            Guid.NewGuid(), [InApp(other), DiscordDm(mutersDiscord), DiscordDm(othersDiscord)], Payload(excursionId),
            CancellationToken.None);

        await using var db = NewContext();
        (await db.AlertDeliveries.Select(d => d.Destination).ToListAsync())
            .Should().BeEquivalentTo(new[] { other.ToString(), othersDiscord });
    }

    /// <summary>The directory stores a WhatsApp number without the plus a rule may hold it with.</summary>
    [Fact]
    public async Task A_muted_members_WhatsApp_number_is_skipped_when_the_rule_holds_it_with_a_plus()
    {
        var excursionId = Guid.NewGuid();
        var muter = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            AddMembers(seed, muter);
            seed.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = muter, AlertExcursionId = excursionId,
            });
            var link = DiscordLink("15550001111", muter);
            link.Platform = "whatsapp";
            seed.ChatIdentityDirectory.Add(link);
            await seed.SaveChangesAsync();
        }
        AlertRuleChannelSnapshot WhatsApp(string number) =>
            new(Guid.NewGuid(), Guid.NewGuid(), ChannelType.WhatsAppDm, number, null, 0);

        await CreateService().DispatchAsync(
            Guid.NewGuid(), [WhatsApp("+15550001111"), WhatsApp("+15550002222")], Payload(excursionId), CancellationToken.None);

        await using var db = NewContext();
        (await db.AlertDeliveries.Select(d => d.Destination).ToListAsync()).Should().Equal("+15550002222");
    }

    [Fact]
    public async Task A_mute_does_not_skip_another_member_who_has_the_same_id_on_another_platform()
    {
        const string sharedId = "111111111111111111";
        var excursionId = Guid.NewGuid();
        var muter = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            AddMembers(seed, muter, other);
            seed.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = muter, AlertExcursionId = excursionId,
            });
            var telegram = DiscordLink(sharedId, other);
            telegram.Platform = "telegram";
            seed.ChatIdentityDirectory.AddRange(DiscordLink(sharedId, muter), telegram);
            await seed.SaveChangesAsync();
        }

        await CreateService().DispatchAsync(
            Guid.NewGuid(),
            [DiscordDm(sharedId), DiscordDm(sharedId) with { ChannelType = ChannelType.TelegramDm }],
            Payload(excursionId), CancellationToken.None);

        await using var db = NewContext();
        (await db.AlertDeliveries.Select(d => d.ChannelType).ToListAsync()).Should().Equal(ChannelType.TelegramDm);
    }

    [Fact]
    public async Task A_deactivated_subjects_linked_chat_gets_no_alert_and_an_active_ones_still_does()
    {
        const string deactivatedDiscord = "333333333333333333";
        const string activeDiscord = "444444444444444444";
        var deactivated = Guid.NewGuid();
        var active = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            AddMembers(seed, deactivated, active);
            seed.Subjects.Local.Single(s => s.Id == deactivated).IsActive = false;
            seed.ChatIdentityDirectory.AddRange(
                DiscordLink(deactivatedDiscord, deactivated), DiscordLink(activeDiscord, active));
            await seed.SaveChangesAsync();
        }

        await CreateService().DispatchAsync(
            Guid.NewGuid(), [DiscordDm(deactivatedDiscord), DiscordDm(activeDiscord)], Payload(Guid.NewGuid()),
            CancellationToken.None);

        await using var db = NewContext();
        var deliveries = await db.AlertDeliveries.ToDictionaryAsync(d => d.Destination);
        deliveries[deactivatedDiscord].Status.Should().Be("failed");
        deliveries[deactivatedDiscord].LastError.Should().Contain("no member of this site has linked");
        deliveries[activeDiscord].LastError.Should().BeNull();
    }

    [Fact]
    public async Task A_mute_of_another_excursion_does_not_skip_this_one()
    {
        var muter = Guid.NewGuid();
        await using (var seed = NewContext())
        {
            AddMembers(seed, muter);
            seed.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(), TenantId = Tenant, SubjectId = muter, AlertExcursionId = Guid.NewGuid(),
            });
            await seed.SaveChangesAsync();
        }

        await CreateService().DispatchAsync(
            Guid.NewGuid(), [InApp(muter)], Payload(Guid.NewGuid()), CancellationToken.None);

        _notifications.Verify(NotificationFor(muter), Times.Once);
    }

    private static System.Linq.Expressions.Expression<Func<IInAppNotificationService, Task<Core.Models.InAppNotificationDto>>>
        NotificationFor(Guid subjectId) =>
        n => n.CreateNotificationAsync(
            subjectId.ToString(),
            InAppNotificationType.AlertFiring,
            It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(),
            It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>());
}
