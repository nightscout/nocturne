using FluentAssertions;
using Nocturne.API.Services.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// <see cref="InvalidUploads{TUpload}"/> groups the copies of one record by the rule's key, so
/// spellings of an id the store keys as one row settle as one record.
/// </summary>
[Trait("Category", "Unit")]
public class InvalidUploadsKeyTests
{
    private sealed class Upload(string id, int index, bool? isValid)
    {
        public string Id { get; } = id;
        public int Index { get; } = index;
        public bool? IsValid { get; set; } = isValid;
    }

    private static InvalidUploadRule<Upload> Rule(
        Func<string, string>? key, ISet<string>? live = null, ISet<string>? deleted = null, List<string[]>? asked = null) =>
        new(
            u => u.Id,
            u => u.Index,
            u => u.IsValid,
            (u, valid) => u.IsValid = valid,
            u => live?.Contains(u.Id) ?? false,
            _ => true,
            (ids, _) =>
            {
                asked?.Add([.. ids]);
                return Task.FromResult<IReadOnlySet<string>>(ids.Where(id => deleted?.Contains(id) ?? false).ToHashSet());
            },
            Key: key);

    private static string Lower(string id) => id.ToLowerInvariant();

    [Fact]
    public async Task Two_invalid_spellings_of_one_key_store_the_last_once()
    {
        var first = new Upload("AB", 0, false);
        var last = new Upload("ab", 1, false);
        List<Upload> batch = [first, last];
        List<string[]> asked = [];

        var sorted = await InvalidUploads<Upload>.SortAsync(batch, batch, Rule(Lower, asked: asked), CancellationToken.None);

        sorted.StoredDeleted.Should().Equal(last);
        sorted.Writing.Should().BeEmpty();
        asked.Should().ContainSingle().Which.Should().Equal("AB");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_earlier_spelling_takes_the_validity_of_the_last(bool earlierValid)
    {
        var earlier = new Upload("AB", 0, earlierValid ? null : false);
        var last = new Upload("ab", 1, earlierValid ? false : null);
        List<Upload> batch = [earlier, last];

        var sorted = await InvalidUploads<Upload>.SortAsync(batch, batch, Rule(Lower), CancellationToken.None);

        earlier.IsValid.Should().Be(last.IsValid);
        if (earlierValid)
        {
            sorted.Writing.Should().BeEmpty();
            sorted.StoredDeleted.Should().Equal(last);
        }
        else
        {
            sorted.Writing.Should().Equal(earlier, last);
            sorted.StoredDeleted.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_deleted_row_answers_every_spelling_of_its_key()
    {
        List<Upload> batch = [new("AB", 0, false), new("ab", 1, false)];

        var sorted = await InvalidUploads<Upload>.SortAsync(batch, batch, Rule(Lower, deleted: new HashSet<string> { "AB" }), CancellationToken.None);

        sorted.StoredDeleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Spellings_the_key_keeps_apart_are_different_records()
    {
        var first = new Upload("AB", 0, false);
        var second = new Upload("ab", 1, null);
        List<Upload> batch = [first, second];

        var sorted = await InvalidUploads<Upload>.SortAsync(batch, batch, Rule(null), CancellationToken.None);

        sorted.StoredDeleted.Should().Equal(first);
        sorted.Writing.Should().Equal(second);
    }
}
