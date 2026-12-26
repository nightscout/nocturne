using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests.Entries;

[Collection(NonUtcHostCollection.Name)]
[Trait("Category", "Unit")]
public sealed class EntryDateStringCultureTests
{
    private const string Format = "yyyy-MM-ddTHH:mm:ss.fffZ";

    private static readonly long Mills =
        new DateTimeOffset(2026, 9, 26, 8, 5, 7, 123, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("fa-IR")]
    [InlineData("th-TH")]
    public void DateString_IsInvariantUnderTheServerCulture(string culture)
    {
        using var _ = new CultureScope(culture);
        DateTimeOffset.FromUnixTimeMilliseconds(Mills).ToString(Format)
            .Should().NotBe("2026-09-26T08:05:07.123Z");

        var entry = new Entry { Mills = Mills };

        entry.DateString.Should().Be("2026-09-26T08:05:07.123Z");
    }
}
