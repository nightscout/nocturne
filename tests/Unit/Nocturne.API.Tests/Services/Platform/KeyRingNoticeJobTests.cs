using Microsoft.Extensions.Configuration;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.API.Tests.Services.Platform;

public class KeyRingNoticeJobTests
{
    private readonly PlatformNoticeBoard _board = new();

    [Fact]
    public async Task Without_the_secret_every_platform_admin_is_told_once_in_their_tenant()
    {
        await RunAsync(secret: null);
        await RunAsync(secret: null);

        _board.Sent.Should().BeEquivalentTo(new[] { PlatformNoticeBoard.First, PlatformNoticeBoard.Second }.Select(admin => (
            admin.TenantId,
            admin.SubjectId.ToString(),
            InAppNotificationType.SystemKeyRingUnencrypted.ToWireString(),
            NotificationLabel.KeyRingUnencrypted.ToWireString(),
            (string?)NotificationLabel.KeyRingUnencryptedSubtitle.ToWireString())));
        _board.Archived.Should().BeEmpty();
        _board.Log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("the-data-protection-key-set-after-the-upgrade")]
    public async Task The_job_comes_due_again_an_hour_after_each_run(string? secret)
    {
        var startedAt = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        var outcome = await RunAsync(secret, startedAt);

        outcome.Should().Be(JobOutcome.Resume(null, startedAt.AddHours(1)));
    }

    [Fact]
    public async Task Once_the_secret_is_set_the_standing_notices_are_archived_and_none_is_sent()
    {
        var standing = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = PlatformNoticeBoard.First.SubjectId.ToString(),
            Type = InAppNotificationType.SystemKeyRingUnencrypted.ToWireString(),
            SourceId = KeyRingNoticeJob.Notice.SourceId,
        };
        _board.Active.Add(standing);

        await RunAsync(secret: "the-data-protection-key-set-after-the-upgrade");

        _board.Sent.Should().BeEmpty();
        _board.Archived.Should().Equal((PlatformNoticeBoard.First.SubjectId.ToString(), standing.Id, NotificationArchiveReason.Completed));
    }

    [Fact]
    public async Task A_new_notice_leaves_the_standing_notices_of_another_type_alone()
    {
        var other = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = PlatformNoticeBoard.First.SubjectId.ToString(),
            Type = InAppNotificationType.SystemUpdateAvailable.ToWireString(),
            SourceId = "another-source-id",
        };
        _board.Active.Add(other);

        await RunAsync(secret: null);

        _board.Sent.Should().Contain(s => s.UserId == PlatformNoticeBoard.First.SubjectId.ToString());
        _board.Archived.Should().BeEmpty();
    }

    private Task<JobOutcome> RunAsync(string? secret, DateTimeOffset? startedAt = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.DataProtectionKey] = secret,
            })
            .Build();
        return _board.RunAsync(notices => new KeyRingNoticeJob(new KeyRingSecret(configuration), notices), startedAt);
    }
}
