namespace Nocturne.Infrastructure.Data.Tests;

[Trait("Category", "Unit")]
public class StorableTextTests
{
    [Theory]
    [InlineData(@"\ud83d\ude00", @"\ud83d\ude00")]
    [InlineData(@"\ud83d", @"\ufffd")]
    [InlineData(@"\ude00", @"\ufffd")]
    [InlineData(@"\ud83d\ude00\ude00", @"\ud83d\ude00\ufffd")]
    [InlineData(@"\\ud83d\ude00", @"\\ud83d\ufffd")]
    [InlineData(@"\\\ud83d\ude00", @"\\\ud83d\ude00")]
    [InlineData(@"\\ude00", @"\\ude00")]
    [InlineData(@"\u0000\\u0000", @"\ufffd\\u0000")]
    public void Each_escape_no_string_can_hold_is_replaced_and_every_other_stays(string json, string repaired) =>
        StorableText.RepairJsonEscapes(json).Should().Be(repaired);
}
