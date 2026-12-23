using Nocturne.Core.Contracts.Multitenancy;
using FluentAssertions;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A direct-message channel is stamped with the member its linked account belongs to. The stamp only
/// names the member for the channel's "no recipient" state and never delivers, so it is written
/// whether or not the member's subject is active, and a rule saved again while the member is
/// deactivated does not lose it.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRuleChannelWriterTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private const string Account = "123456789012345678";

    private static async Task<AlertRuleChannelWrite> WriteAsync(bool subjectIsActive)
    {
        var member = Guid.CreateVersion7();
        await using var db = TestDbContextFactory.CreateInMemoryContext($"channel_writer_{Guid.NewGuid()}");
        db.TenantId = Tenant;
        db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member", IsActive = subjectIsActive });
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(), Platform = "discord", PlatformUserId = Account, TenantId = Tenant,
            NocturneUserId = member, Label = "home", DisplayName = "Home",
        });
        await db.SaveChangesAsync();

        var writes = await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ToWritesAsync(
            [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.DiscordDm, Destination = Account }],
            saverId: null, saverAccessEndsAt: null, db, CancellationToken.None);

        var write = writes.Single();
        write.RecipientSubjectId.Should().Be(member);
        return write;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_direct_message_channel_names_the_linked_member_whether_or_not_their_subject_is_active(
        bool subjectIsActive) =>
        await WriteAsync(subjectIsActive);

    [Theory]
    [InlineData(ChannelType.DiscordDm, "Link Discord in your settings, under Chat accounts, or enter a Discord user ID as the destination.")]
    [InlineData(ChannelType.TelegramDm, "Send /connect to the Nocturne bot in Telegram, or enter a Telegram user ID as the destination.")]
    [InlineData(ChannelType.WhatsAppDm, "Send /connect to the Nocturne bot in WhatsApp, or enter a WhatsApp number as the destination.")]
    public async Task A_direct_message_channel_with_no_linked_account_is_refused_with_the_way_to_link_one(
        ChannelType channelType, string instruction)
    {
        await using var db = TestDbContextFactory.CreateInMemoryContext($"channel_writer_{Guid.NewGuid()}");
        db.TenantId = Tenant;

        var error = await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ResolveAndValidateAsync(
            [new CreateAlertRuleChannelRequest { ChannelType = channelType, Destination = "" }],
            new HashSet<string>(), db, Mock.Of<ITenantMembershipRepository>(), Guid.CreateVersion7(),
            DateTime.UtcNow, CancellationToken.None);

        error.Should().EndWith(instruction);
    }
}
