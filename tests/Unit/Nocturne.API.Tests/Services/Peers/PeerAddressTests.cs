using FluentAssertions;
using Nocturne.API.Services.Peers;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

public class PeerAddressTests
{
    [Theory]
    [InlineData("https://nocturne.example", "https://nocturne.example")]
    [InlineData("https://nocturne.example/", "https://nocturne.example")]
    [InlineData("  https://Nocturne.Example  ", "https://nocturne.example")]
    [InlineData("https://nocturne.example:443", "https://nocturne.example")]
    [InlineData("https://nocturne.example:8443", "https://nocturne.example:8443")]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    [InlineData("https://[2001:DB8::1]:8443", "https://[2001:db8::1]:8443")]
    [InlineData("https://nocturne.example.", "https://nocturne.example")]
    [InlineData("https://Nocturne.Example.:8443/", "https://nocturne.example:8443")]
    public void AServerAddressHasOneForm(string written, string expected)
    {
        PeerAddress.TryNormalize(written, out var address).Should().BeTrue();
        address.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nocturne.example")]
    [InlineData("http://nocturne.example")]
    [InlineData("https://someone:secret@nocturne.example")]
    [InlineData("https://nocturne.example/a-site")]
    [InlineData("https://nocturne.example?x=1")]
    [InlineData("https://nocturne.example#top")]
    [InlineData("ftp://nocturne.example")]
    [InlineData("https://nocturne.example..")]
    [InlineData("https://.")]
    public void AnythingButABareHttpsOriginIsRefused(string? written)
    {
        PeerAddress.TryNormalize(written, out var address).Should().BeFalse();
        address.Should().BeNull();
    }

    [Fact]
    public void AnAddressTooLongToStoreIsRefused()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 60), 5));

        PeerAddress.TryNormalize($"https://{host}", out _).Should().BeFalse();
    }
}
