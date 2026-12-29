using System.Text;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Filters;

namespace Nocturne.API.Tests.Filters;

[Trait("Category", "Unit")]
public class JsonBodySizeFilterTests
{
    private static async Task<int> ReadAsync(
        string body, int maxObjects, int maxItems, int chunk = 7, Encoding? encoding = null)
    {
        var counted = new CountedJsonStream(
            new MemoryStream((encoding ?? Encoding.UTF8).GetBytes(body)), maxObjects, maxItems, readsText: encoding is null);
        var total = 0;
        var buffer = new byte[chunk];
        int read;
        while ((read = await counted.ReadAsync(buffer)) > 0)
            total += read;
        return total;
    }

    private static async Task RefusedAsync(string body, int maxObjects, int maxItems, Encoding? encoding = null)
    {
        foreach (var chunk in new[] { 1, 7, 4096 })
        {
            var read = () => ReadAsync(body, maxObjects, maxItems, chunk, encoding);
            (await read.Should().ThrowAsync<BadHttpRequestException>())
                .Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        }
    }

    [Theory]
    [InlineData("""[{},{},{}]""", 3, 3)]
    [InlineData("""{"entries":[{"a":1,"b":2},{"a":1}],"bins":[1]}""", 3, 3)]
    [InlineData("""{"a":1,"b":2,"c":{"d":3,"e":4}}""", 2, 0)]
    [InlineData("""{"a":[[1,2],[3]],"b":4,"c":5}""", 1, 5)]
    public async Task ABodyAtItsLimits_IsRead_AndOnePastEitherIsRefused(string body, int objects, int items)
    {
        (await ReadAsync(body, objects, items)).Should().Be(body.Length);

        await RefusedAsync(body, objects - 1, items);
        if (items > 0)
            await RefusedAsync(body, objects, items - 1);
    }

    [Theory]
    [InlineData("""["{{{[,,,"]""")]
    [InlineData("""["a\"{{{[,,,"]""")]
    [InlineData("""["a\\\"{{{[,,,"]""")]
    public async Task TheTextOfAString_IsNotCounted(string body) =>
        (await ReadAsync(body, 0, 1, chunk: 1)).Should().Be(body.Length);

    [Fact]
    public async Task ATextThatEndsWithABackslash_DoesNotHideWhatFollows() =>
        await RefusedAsync("""["a\\",{},{}]""", 1, 9);

    [Fact]
    public async Task ABodyInAnotherEncoding_IsCountedWhateverItsTextHolds() =>
        await RefusedAsync("[\"\u2222\",{},{}]", 1, 9, Encoding.Unicode);
}
