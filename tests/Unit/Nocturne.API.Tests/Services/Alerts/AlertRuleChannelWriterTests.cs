using FluentAssertions;
using Moq;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A direct-message channel is stamped with the member its linked account belongs to, whether or not the
/// member's subject is active, so a rule saved again while the member is deactivated does not lose it.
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

    private static async Task<string?> RefusalOf(params CreateAlertRuleChannelRequest[] channels)
    {
        await using var db = TestDbContextFactory.CreateInMemoryContext($"channel_writer_{Guid.NewGuid()}");
        db.TenantId = Tenant;
        return await new AlertRuleChannelWriter(Mock.Of<ISecretEncryptionService>()).ResolveAndValidateAsync(
            [.. channels], AlertRuleChannelWriter.NoStoredRecipients, db, Mock.Of<ITenantMembershipRepository>(),
            subjectId: null, DateTime.UtcNow, CancellationToken.None);
    }

    private static CreateAlertRuleChannelRequest Webhook(string destination) =>
        new() { ChannelType = ChannelType.Webhook, Destination = destination };

    [Theory]
    [InlineData(ChannelType.TelegramDm)]
    [InlineData(ChannelType.InApp)]
    [InlineData(ChannelType.DeviceAction)]
    [InlineData(ChannelType.WhatsAppDm)]
    public async Task A_refused_destination_is_not_quoted_in_the_refusal(ChannelType type)
    {
        var refusal = await RefusalOf(new CreateAlertRuleChannelRequest { ChannelType = type, Destination = "s3cret\ntopic" });

        refusal.Should().Contain("destination must be").And.EndWith(".").And.NotContain("s3cret").And.NotContain("topic");
    }

    [Fact]
    public async Task A_rule_holds_its_most_channels_and_no_more()
    {
        var most = Enumerable.Range(0, AlertRuleLimits.MaxChannels).Select(i => Webhook($"https://a.example/{i}")).ToArray();

        (await RefusalOf(most)).Should().BeNull();
        (await RefusalOf([.. most, Webhook("https://a.example/more")])).Should().NotBeNull();
    }

    [Fact]
    public async Task A_webhook_channel_names_its_most_addresses_and_no_more()
    {
        var most = string.Join(',', Enumerable.Range(0, WebhookRequestSender.MaxUrls).Select(i => $"http://a.co/{i}"));

        (await RefusalOf(Webhook(most))).Should().BeNull();
        (await RefusalOf(Webhook(most + ",http://b"))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_destination_is_as_long_as_its_column_and_no_longer()
    {
        var longest = "https://a.example/".PadRight(ColumnLengths.AlertRuleChannel.Destination, 'x');

        (await RefusalOf(Webhook(longest))).Should().BeNull();
        (await RefusalOf(Webhook(longest + "x"))).Should().NotBeNull();
    }
}
