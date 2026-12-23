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

    private static async Task<(Guid Member, AlertRuleChannelWrite Write)> WriteAsync(
        bool subjectIsActive = true, string platform = "discord", string account = Account,
        ChannelType type = ChannelType.DiscordDm, string? destination = null,
        CreateAlertRuleChannelRequest? beside = null, Guid? saver = null, DateTime? saverAccessEndsAt = null)
    {
        var member = Guid.CreateVersion7();
        await using var db = TestDbContextFactory.CreateInMemoryContext($"channel_writer_{Guid.NewGuid()}");
        db.TenantId = Tenant;
        db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member", IsActive = subjectIsActive });
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(), Platform = platform, PlatformUserId = account, TenantId = Tenant,
            NocturneUserId = member, Label = "home", DisplayName = "Home",
        });
        await db.SaveChangesAsync();

        var message = new CreateAlertRuleChannelRequest { ChannelType = type, Destination = destination ?? account };
        var writes = await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ToWritesAsync(
            beside is null ? [message] : [beside, message], saver, saverAccessEndsAt, db, CancellationToken.None);

        return (member, writes.Single(w => w.ChannelType == type));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_direct_message_channel_names_the_linked_member_whether_or_not_their_subject_is_active(
        bool subjectIsActive)
    {
        var (member, write) = await WriteAsync(subjectIsActive);

        write.RecipientSubjectId.Should().Be(member);
    }

    /// <summary>
    /// A direct message saved without its member would count as a typed number: it would go on after that
    /// member unlinks the account, and stop when the access of whoever saved the rule ends.
    /// </summary>
    [Fact]
    public async Task A_direct_message_beside_another_kind_of_channel_goes_to_the_member_who_linked_the_account()
    {
        var saver = Guid.CreateVersion7();

        var (member, write) = await WriteAsync(
            platform: "whatsapp", account: "15550001111", type: ChannelType.WhatsAppDm, destination: "+15550001111",
            beside: new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp, Destination = saver.ToString() },
            saver: saver, saverAccessEndsAt: new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc));

        (write.RecipientSubjectId, write.AddedBySubjectId, write.StopsAt)
            .Should().Be(((Guid?)member, (Guid?)null, (DateTime?)null));
    }
}
