using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ProfileIdTests
{
    private const string Upper = "0B8E9F7A-1C2D-4E3F-8A9B-0C1D2E3F4A5B";

    [Theory]
    [InlineData(Upper, "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b")]
    [InlineData("0B8E9F7A1C2D4E3F8A9B0C1D2E3F4A5B", "0b8e9f7a1c2d4e3f8a9b0c1d2e3f4a5b")]
    [InlineData("507F1F77BCF86CD799439011", "507F1F77BCF86CD799439011")]
    [InlineData("Profile-ABC", "Profile-ABC")]
    [InlineData(null, null)]
    public void TheIdOfAProfileIsStoredInLowerCaseWhenItIsAUuid_AndAsSentOtherwise(string? sent, string? stored)
    {
        new Profile { Id = sent }.Id.Should().Be(stored);
        JsonSerializer.Deserialize<Profile>("{\"_id\":" + JsonSerializer.Serialize(sent) + "}")!.Id.Should().Be(stored);
    }

    [Fact]
    public void TheCaseOfAStoreNameIsKept()
    {
        var json = "{\"_id\":\"" + Upper + "\",\"defaultProfile\":\"Weekday-ABC\",\"store\":{\"Weekday-ABC\":{}}}";
        var profile = JsonSerializer.Deserialize<Profile>(json)!;

        profile.Id.Should().Be(Upper.ToLowerInvariant());
        profile.Store.Keys.Should().Equal("Weekday-ABC");
    }
}
