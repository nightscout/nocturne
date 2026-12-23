using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientDeviceIdsTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Ids_minted_one_after_another_sort_in_the_order_they_were_minted()
    {
        var ids = Enumerable.Range(0, 5000).Select(_ => PatientDeviceIds.Next()).ToList();

        ids.Should().BeInAscendingOrder();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().OnlyContain(id => id.Version == 7 && (id.Variant & 0xC) == 0x8);
    }

    [Fact]
    public void An_id_minted_in_the_same_millisecond_or_after_the_clock_went_back_still_sorts_last()
    {
        var first = PatientDeviceIds.Next(Guid.CreateVersion7(Now));
        var same = PatientDeviceIds.Next(Guid.CreateVersion7(Now));
        var earlier = PatientDeviceIds.Next(Guid.CreateVersion7(Now.AddSeconds(-5)));

        same.CompareTo(first).Should().BePositive();
        earlier.CompareTo(same).Should().BePositive();
        earlier.Version.Should().Be(7);
    }

    [Fact]
    public void A_candidate_after_the_last_id_is_kept_and_one_equal_to_it_is_moved_past_it()
    {
        var last = PatientDeviceIds.Next();
        var later = PatientDeviceIds.After(PatientDeviceIds.After(last));

        PatientDeviceIds.Next(later).Should().Be(later);
        PatientDeviceIds.Next(later).Should().Be(PatientDeviceIds.After(later));
    }

    [Fact]
    public void The_id_after_another_adds_one_to_its_random_tail()
    {
        var id = Guid.Parse("0190a1b2-c3d4-7e5f-8a6b-7c8d9e0f1a2b");

        PatientDeviceIds.After(id).Should().Be(Guid.Parse("0190a1b2-c3d4-7e5f-8a6b-7c8d9e0f1a2c"));
        PatientDeviceIds.After(Guid.Parse("0190a1b2-c3d4-7e5f-8a6b-7c8dffffffff"))
            .Should().Be(Guid.Parse("0190a1b2-c3d4-7e5f-8a6b-7c8e00000000"), "the carry runs through the tail");
    }

    [Fact]
    public void The_id_after_one_whose_tail_is_spent_is_a_millisecond_later()
    {
        var spent = Guid.Parse("0190a1b2-c3d4-7e5f-bfff-ffffffffffff");

        var after = PatientDeviceIds.After(spent);

        after.ToString()[..13].Should().Be("0190a1b2-c3d5");
        after.Version.Should().Be(7);
        (after.Variant & 0xC).Should().Be(0x8);
        after.CompareTo(spent).Should().BePositive();
    }

    [Fact]
    public void Ids_sort_by_compare_to_as_postgresql_sorts_their_bytes()
    {
        Guid[] ids =
        [
            Guid.Parse("80000000-0000-7000-8000-000000000000"),
            Guid.Parse("7fffffff-0000-7000-8000-000000000000"),
            Guid.Parse("00000000-8000-7000-8000-000000000000"),
            Guid.Parse("00000000-0000-8000-8000-000000000000"),
            Guid.Parse("00000000-0000-7000-9000-000000000000"),
            Guid.Parse("00000000-0000-7000-8000-000000000001"),
        ];

        ids.Order().Should().Equal(ids.OrderBy(id => id.ToString(), StringComparer.Ordinal));
    }
}
