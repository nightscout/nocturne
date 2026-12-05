using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ProfileUploaderFieldsTests
{
    [Theory]
    [InlineData("\"n1\"")]
    [InlineData("1764759600123")]
    public void An_NSCLIENT_ID_is_served_as_it_was_sent_after_the_record_is_read_back(string sent)
    {
        var profile = JsonSerializer.Deserialize<Profile>($$"""{"defaultProfile":"Default","NSCLIENT_ID":{{sent}}}""")!;
        var kept = ProfileUploaderFields.Keep(null, profile);
        var readBack = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));

        var served = new Profile();
        ProfileUploaderFields.Restore(served, readBack);

        JsonSerializer.SerializeToElement(served).GetProperty("NSCLIENT_ID").GetRawText().Should().Be(sent);
    }

    [Fact]
    public void A_date_is_served_as_it_was_sent_after_the_record_is_read_back()
    {
        var profile = JsonSerializer.Deserialize<Profile>("""{"defaultProfile":"Default","date":1764759600123}""")!;
        var kept = ProfileUploaderFields.Keep(null, profile);
        var readBack = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));

        var served = new Profile();
        ProfileUploaderFields.Restore(served, readBack);

        JsonSerializer.SerializeToElement(served).GetProperty("date").GetRawText().Should().Be("1764759600123");
    }

    [Fact]
    public void A_profile_sent_without_an_NSCLIENT_ID_serves_none()
    {
        var served = new Profile();
        ProfileUploaderFields.Restore(served, ProfileUploaderFields.Keep(null, new Profile()));

        JsonSerializer.SerializeToElement(served).TryGetProperty("NSCLIENT_ID", out _).Should().BeFalse();
    }
}
