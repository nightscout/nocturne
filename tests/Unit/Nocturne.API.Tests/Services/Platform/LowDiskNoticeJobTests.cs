using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Platform;

public class LowDiskNoticeJobTests
{
    private const long Gib = 1L << 30;
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

    private readonly PlatformNoticeBoard _board = new();
    private DateTimeOffset _now = Start;
    private JobCursor? _cursor;

    [Theory]
    [InlineData(2 * Gib, 0)]
    [InlineData(2 * Gib - 1, 2)]
    [InlineData(0, 2)]
    public async Task Every_platform_admin_is_told_when_less_than_two_gigabytes_are_free(long free, int told)
    {
        await RunAsync(free);

        _board.Sent.Should().HaveCount(told);
        _board.Sent.Should().OnlyContain(n =>
            n.Type == "system.database_disk_low" && n.Title == "database_disk_low" && n.Subtitle == "database_disk_low_subtitle");
        _board.Sent.Select(n => n.TenantId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task While_the_disk_stays_low_each_admin_is_told_once()
    {
        await RunAsync(Gib);
        await RunAsync(Gib / 2);
        await RunAsync(2 * Gib + 1);

        _board.Sent.Should().HaveCount(2);
        _board.Active.Should().HaveCount(2, "a little more room than the mark is not room again");
    }

    [Fact]
    public async Task The_notice_goes_when_there_is_room_again_and_comes_back_when_the_disk_runs_low_again()
    {
        await RunAsync(Gib);
        await RunAsync(5 * Gib / 2);

        _board.Active.Should().BeEmpty();
        _board.Archived.Should().HaveCount(2).And.OnlyContain(a => a.Reason == NotificationArchiveReason.Completed);

        await RunAsync(2 * Gib + 1);
        _board.Active.Should().BeEmpty("the disk is not low again until it is under the first mark");

        await RunAsync(Gib);
        _board.Active.Should().HaveCount(2);
        _board.Sent.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_disk_that_cannot_be_read_now_leaves_the_notice_and_when_it_began()
    {
        await RunAsync(Gib);
        await RunAsync(free: null);
        _board.Active.Should().HaveCount(2);

        await RunAsync(Gib);
        _board.Sent.Should().HaveCount(2, "it is the same time of low room");
    }

    [Fact]
    public async Task A_disk_that_is_no_longer_named_takes_its_notice_along_and_one_never_named_sends_none()
    {
        await RunAsync(free: null, named: false);
        _board.Sent.Should().BeEmpty();

        await RunAsync(Gib);
        await RunAsync(free: null, named: false);
        _board.Active.Should().BeEmpty();
    }

    private async Task RunAsync(long? free, bool named = true)
    {
        var disk = new Mock<IDatabaseDisk>();
        disk.SetupGet(d => d.IsNamed).Returns(named);
        disk.Setup(d => d.Read()).Returns(free is { } bytes ? new DiskSpace(10 * Gib, 10 * Gib - bytes, bytes) : null);

        var outcome = await _board.RunAsync(notices => new LowDiskNoticeJob(disk.Object, notices), _now, _cursor);

        var next = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject;
        next.NextDueAt.Should().Be(_now + LowDiskNoticeJob.CheckInterval);
        (_now, _cursor) = (next.NextDueAt, next.Cursor);
    }
}
