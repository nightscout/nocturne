using System.Text;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class JsonCountsTests
{
    private static (int Objects, int Items, int Records) Count(string json, int chunk, Encoding? encoding = null)
    {
        var counts = new JsonCounts(readsText: encoding is null);
        foreach (var piece in (encoding ?? Encoding.UTF8).GetBytes(json).Chunk(chunk))
            counts.Add(piece);
        return (counts.Objects, counts.Items, counts.Records);
    }

    [Theory]
    [InlineData("""[{},{},{}]""", 3, 3, 3)]
    [InlineData("""{"data":[{"a":1},{"a":[1,2,3]}],"b":4}""", 3, 5, 2)]
    [InlineData("""[{"a":{"b":[1,2]}}]""", 2, 3, 1)]
    [InlineData("""["{{{[,,,","a\"[,"]""", 0, 2, 2)]
    public void A_text_is_counted_the_same_in_pieces_of_any_length(string json, int objects, int items, int records)
    {
        foreach (var chunk in new[] { 1, 3, 4096 })
            Count(json, chunk).Should().Be((objects, items, records));
    }

    [Fact]
    public void Texts_after_one_another_are_counted_together()
    {
        var counts = new JsonCounts(readsText: true);
        counts.Add("[{},{}]"u8);
        counts.Add("[{}]"u8);

        counts.Records.Should().Be(3);
    }

    [Fact]
    public void Another_encoding_is_counted_whatever_its_text_holds()
    {
        const string json = "[\"\u2222\",{},{}]";
        byte[] marked = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(json)];
        var counts = new JsonCounts(readsText: true);
        counts.Add(marked);

        counts.Objects.Should().Be(2);
        Count(json, 4096, Encoding.Unicode).Objects.Should().Be(2);
    }

    [Fact]
    public void A_bracket_in_a_text_hides_no_item_where_the_text_is_not_told_apart()
    {
        var declared = new JsonCounts(readsText: false);
        declared.Add("""["{{{",0,0,0]"""u8);
        var broken = new JsonCounts(readsText: true);
        broken.Add([.. "[\""u8, 0xFE, .. "{{{\",0,0,0]"u8]);

        declared.Items.Should().Be(4);
        declared.Records.Should().Be(4);
        broken.Items.Should().Be(4);
        broken.Records.Should().Be(4);
    }
}
