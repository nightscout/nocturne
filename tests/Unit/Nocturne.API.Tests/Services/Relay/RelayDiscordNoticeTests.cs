using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>Who hears that Nocturne Relay holds no link for their Discord account, and when the notice goes.</summary>
[Trait("Category", "Unit")]
public sealed class RelayDiscordNoticeTests
{
    private static readonly Guid Tenant = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private const string DiscordUser = "123456789012345678";

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"relay_discord_notice_{Guid.NewGuid()}", Tenant);
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly InMemoryRelayDiscordStore _store = new() { Record = new RelayDiscordRecord("1100000000000000001", "K7Q2.M9XD") };
    private readonly Guid _member = Guid.CreateVersion7();

    private RelayDiscordNotice Notice() =>
        new(_factory.AsNocturneFactory(), _store, _notifications.Object, NullLogger<RelayDiscordNotice>.Instance);

    private async Task<Guid> SeedAsync(bool viaRelay = true, ChannelType channelType = ChannelType.DiscordDm)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.Subjects.Add(new SubjectEntity { Id = _member, Name = "dana" });
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(),
            Platform = "discord",
            PlatformUserId = DiscordUser,
            TenantId = Tenant,
            NocturneUserId = _member,
            Label = "home",
            DisplayName = "home",
        });
        var delivery = new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertInstanceId = Guid.CreateVersion7(),
            ChannelType = channelType,
            Destination = DiscordUser,
            ViaRelay = viaRelay,
        };
        db.AlertDeliveries.Add(delivery);
        await db.SaveChangesAsync();
        return delivery.Id;
    }

    [Fact]
    public async Task TheMemberTheAccountIsLinkedToHearsItWithTheConnectCode()
    {
        var delivery = await SeedAsync();

        await Notice().RaiseAsync(delivery, CancellationToken.None);

        _notifications.Verify(n => n.CreateNotificationUnlessActiveAsync(
            _member.ToString(),
            InAppNotificationType.SystemRelayDiscordNotLinked,
            NotificationLabel.RelayDiscordNotLinked.ToWireString(),
            DiscordUser,
            NotificationCategory.ActionRequired,
            RelayDiscordNotice.Source,
            null,
            It.Is<Dictionary<string, object>>(m => (string)m[RelayDiscordNotice.ConnectCodeKey] == "K7Q2.M9XD"),
            It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoCodeIsNamedWhileTheRelayDoesNotOfferDiscord()
    {
        var delivery = await SeedAsync();
        _store.Record = new RelayDiscordRecord("1100000000000000001", null);

        await Notice().RaiseAsync(delivery, CancellationToken.None);

        _notifications.Verify(n => n.CreateNotificationUnlessActiveAsync(
            _member.ToString(), InAppNotificationType.SystemRelayDiscordNotLinked, It.IsAny<string>(), DiscordUser,
            It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.Is<Dictionary<string, object>>(m => m.Count == 0), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, ChannelType.DiscordDm)]
    [InlineData(true, ChannelType.DiscordChannel)]
    public async Task ADeliveryThatIsNotADiscordDirectMessageThroughTheRelayTellsNoOne(bool viaRelay, ChannelType channelType)
    {
        var delivery = await SeedAsync(viaRelay, channelType);

        await Notice().RaiseAsync(delivery, CancellationToken.None);
        await Notice().ClearAsync(delivery, CancellationToken.None);

        _notifications.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ADiscordAlertThatArrivesThroughTheRelayArchivesTheNotice()
    {
        var delivery = await SeedAsync();

        await Notice().ClearAsync(delivery, CancellationToken.None);

        _notifications.Verify(n => n.ArchiveBySourceAsync(
            _member.ToString(), InAppNotificationType.SystemRelayDiscordNotLinked, DiscordUser,
            NotificationArchiveReason.ConditionMet, It.IsAny<CancellationToken>()), Times.Once);
    }
}
