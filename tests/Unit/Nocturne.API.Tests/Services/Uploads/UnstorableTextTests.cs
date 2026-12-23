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
}
