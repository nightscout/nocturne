using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class UntoldGroupsTests
{
    private readonly Guid _group = Guid.CreateVersion7();

    /// <summary>A write that tells v4 clients alone leaves the group to an upload that tells v1 and v3 clients too.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_group_a_backfill_starts_is_told_of_by_the_first_upload_under_way(bool upload, bool secondTells)
    {
        var stored = new TaskCompletionSource();
        var opened = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var claimed = new TaskCompletionSource();
        var writes = new[] { LiveAsync(0), LiveAsync(1) };
        await Task.WhenAll(opened.Select(o => o.Task));
        using (UntoldGroups.Watch(WriteOrigin.Backfill))
            UntoldGroups.Started(_group);
        stored.SetResult();

        (await Task.WhenAll(writes)).Should().Equal(true, secondTells);

        async Task<bool> LiveAsync(int order)
        {
            using var write = UntoldGroups.Watch(WriteOrigin.Live, upload);
            opened[order].SetResult();
            await stored.Task;
            if (order == 1)
                await claimed.Task;
            var tells = UntoldGroups.Claim(_group);
            if (order == 0)
                claimed.SetResult();
            return tells;
        }
    }

    /// <summary>A later repository write of one upload links another record into the group.</summary>
    [Fact]
    public void A_write_inside_a_live_write_shares_what_that_one_tells()
    {
        using var upload = UntoldGroups.Watch(WriteOrigin.Live);
        Backfill(_group);

        using (UntoldGroups.Watch(WriteOrigin.Live))
            UntoldGroups.Claim(_group).Should().BeTrue();

        UntoldGroups.Claim(_group).Should().BeTrue();
    }

    [Fact]
    public async Task Groups_started_before_the_write_or_outside_a_backfill_are_not_its_to_tell_of()
    {
        Backfill(_group);
        var linkedByAPass = Guid.CreateVersion7();
        var ofALiveWrite = Guid.CreateVersion7();
        var opened = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var write = LiveAsync();
        await opened.Task;

        UntoldGroups.Started(linkedByAPass);
        using (UntoldGroups.Watch(WriteOrigin.Live))
            UntoldGroups.Started(ofALiveWrite);
        started.SetResult();

        (await write).Should().BeEmpty();

        async Task<List<Guid>> LiveAsync()
        {
            using var live = UntoldGroups.Watch(WriteOrigin.Live);
            opened.SetResult();
            await started.Task;
            return [.. new[] { _group, linkedByAPass, ofALiveWrite }.Where(UntoldGroups.Claim)];
        }
    }

    private static void Backfill(Guid group)
    {
        using (UntoldGroups.Watch(WriteOrigin.Backfill))
            UntoldGroups.Started(group);
    }
}
