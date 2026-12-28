using FluentAssertions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Uploads;

[Trait("Category", "Unit")]
public class UnstorableTextTests
{
    [Theory]
    [InlineData(new int[0], new[] { 0, 2 }, new[] { 0, 2 })]
    [InlineData(new[] { 0 }, new[] { 0 }, new[] { 0, 1 })]
    [InlineData(new[] { 1, 2 }, new[] { 0, 1 }, new[] { 0, 1, 2, 3 })]
    [InlineData(new[] { 0, 3 }, new[] { 2 }, new[] { 0, 3, 4 })]
    public void A_record_the_write_refuses_later_keeps_its_position_in_the_upload(int[] before, int[] later, int[] expected)
    {
        IReadOnlyList<BulkWriteRejection<Food>> At(int[] positions) =>
            [.. positions.Select(p => new BulkWriteRejection<Food>(p, new Food(), "refused"))];

        At(before).WithLater(At(later)).Select(r => r.Index).Should().Equal(expected);
    }

    [Fact]
    public void The_echo_puts_each_refused_record_at_its_submitted_position()
    {
        Food Named(string name) => new() { Name = name };
        var written = new BulkWrite<Food>([Named("b"), Named("d")], 0)
        {
            Rejected = [new(0, Named("a"), "no"), new(2, Named("c"), "no"), new(4, Named("e"), "no")],
        };

        UploadEcho.InSubmittedOrder(written)
            .Select(e => e is Food food ? food.Name : ((System.Text.Json.Nodes.JsonObject)e)["name"]!.GetValue<string>())
            .Should().Equal("a", "b", "c", "d", "e");
    }

    [Theory]
    [InlineData("Exercise", null, true)]
    [InlineData("sleep", null, true)]
    [InlineData("hr-bpm", "bpm", false)]
    [InlineData("steps-total", "steps", false)]
    public void An_activity_is_refused_for_a_long_id_only_where_its_table_keeps_the_id(string type, string? field, bool refused)
    {
        Activity Of(int length) => new()
        {
            Id = new string('i', length),
            Type = type,
            AdditionalProperties = field is null ? null : new() { [field] = 70 },
        };

        (UnstorableText.ReasonFor(Of(256)) is not null).Should().Be(refused);
        UnstorableText.ReasonFor(Of(255)).Should().BeNull();
    }

    [Theory]
    [InlineData(247, null)]
    [InlineData(248, "The _id with the profile name is longer than Nocturne can store (255 characters)")]
    public void A_profile_is_refused_when_its_id_and_a_store_name_do_not_fit_together(int length, string? reason)
    {
        var profile = new Profile { Id = new string('i', length), Store = new() { ["Default"] = new ProfileData() } };

        UnstorableText.ReasonFor(profile).Should().Be(reason);
    }

    /// <summary>A time in microseconds, sent as if it were in milliseconds.</summary>
    private const long Microseconds = 1_767_268_800_000_000;

    [Theory]
    [InlineData(null, 0, Microseconds, null, true)]
    [InlineData(null, -Microseconds, null, "2026-01-01T12:00:00Z", true)]
    [InlineData("2026-01-01T12:00:00Z", Microseconds, Microseconds, null, false)]
    [InlineData(null, 0, Microseconds, "2026-01-01T12:00:00Z", false)]
    [InlineData(null, 1_767_268_800_000, Microseconds, null, false)]
    public void A_profile_is_refused_for_the_time_it_would_start_at(
        string? startDate, long mills, long? date, string? createdAt, bool refused)
    {
        Profile Of(bool? isValid) => new()
        {
            StartDate = startDate,
            Mills = mills,
            Date = date,
            CreatedAt = createdAt,
            IsValid = isValid,
            Store = new() { ["Default"] = new ProfileData() },
        };

        UnstorableText.ReasonFor(Of(null)).Should().Be(refused ? RepresentableInstant.Message : null);
        UnstorableText.ReasonFor(Of(false)).Should().BeNull("a delete names the profile by its id");
    }

    [Theory]
    [InlineData(Microseconds, null, true)]
    [InlineData(-Microseconds, null, true)]
    [InlineData(0, Microseconds, true)]
    [InlineData(1_767_268_800_000, Microseconds, false)]
    [InlineData(0, null, false)]
    public void A_status_or_an_activity_is_refused_for_the_time_it_would_be_dated_by(long mills, long? other, bool refused)
    {
        var reason = refused ? RepresentableInstant.Message : null;

        UnstorableText.TimeReasonFor(new DeviceStatus { Mills = mills, Date = other }).Should().Be(reason);
        UnstorableText.TimeReasonFor(new DeviceStatus { Mills = mills, Date = other, IsValid = false }).Should().BeNull();
        UnstorableText.ReasonFor(new Activity { Type = "Exercise", Mills = mills, Timestamp = other }).Should().Be(reason);
    }

    [Fact]
    public void A_profile_store_that_is_not_written_refuses_nothing()
    {
        var name = new string('n', 200) + "@@@@@1700000000000";

        UnstorableText.ReasonFor(new Profile { Store = new() { [name] = new ProfileData() } }).Should().BeNull();
        UnstorableText.ReasonFor(new Profile { Store = new() { [name] = new ProfileData(), ["Default"] = new ProfileData() } }).Should().BeNull();
    }
}
