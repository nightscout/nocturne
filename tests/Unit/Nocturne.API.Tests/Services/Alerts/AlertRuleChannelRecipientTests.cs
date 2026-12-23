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

[Trait("Category", "Unit")]
public class AlertRuleChannelRecipientTests
{
    /// <summary>
    /// A direct message saved without its member would count as a typed number: it would go on after that
    /// member unlinks the account, and stop when the access of whoever saved the rule ends.
    /// </summary>
    [Fact]
    public async Task A_direct_message_beside_another_kind_of_channel_goes_to_the_member_who_linked_the_account()
    {
        var (tenant, member, saver) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var db = TestDbContextFactory.CreateInMemoryContext($"channel_recipient_{Guid.NewGuid()}");
        db.TenantId = tenant;
        db.Subjects.Add(new SubjectEntity { Id = member, Name = "Member", IsActive = true });
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(), Platform = "whatsapp", PlatformUserId = "15550001111", TenantId = tenant,
            NocturneUserId = member, Label = "home", DisplayName = "Home",
        });
        await db.SaveChangesAsync();

        var writes = await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ToWritesAsync(
            [
                new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp, Destination = saver.ToString() },
                new CreateAlertRuleChannelRequest { ChannelType = ChannelType.WhatsAppDm, Destination = "+15550001111" },
            ],
            saver, saverAccessEndsAt: new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc), db, CancellationToken.None);

        var message = writes.Single(w => w.ChannelType == ChannelType.WhatsAppDm);
        (message.RecipientSubjectId, message.AddedBySubjectId, message.StopsAt)
            .Should().Be(((Guid?)member, (Guid?)null, (DateTime?)null));
    }
}
