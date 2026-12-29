using System.Net;
using FluentAssertions;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Infrastructure.Outbound.Tests;

public class PrivateAddressPermitTests
{
    [Theory]
    [InlineData("http://home.example", "http://HOME.example/api/v1/status?token=x", true)]
    [InlineData("http://home.example", "https://home.example/api", true)]
    [InlineData("http://home.example:1337", "http://home.example:1337/api", true)]
    [InlineData("http://home.example:1337", "https://home.example/api", false)]
    [InlineData("http://home.example", "https://home.example:8443/api", false)]
    [InlineData("https://home.example", "http://home.example/api", false)]
    [InlineData("http://home.example", "http://home.example:5432/", false)]
    [InlineData("http://home.example", "http://home.example.other.example/", false)]
    [InlineData("http://[fd12::7]:1337", "http://[fd12::7]:1337/api", true)]
    [InlineData("not an origin", "http://home.example/", false)]
    public void ThePermit_CoversItsOwnOrigin(string origin, string target, bool covered)
    {
        using var permit = PrivateAddressPermit.Enter([origin]);

        PrivateAddressPermit.Covers(new Uri(target)).Should().Be(covered);
    }

    [Fact]
    public void ThePermit_EndsWithItsScope()
    {
        using (PrivateAddressPermit.Enter(["http://one.example"]))
        {
            using (PrivateAddressPermit.Enter(["http://two.example"]))
                PrivateAddressPermit.Covers(new Uri("http://one.example/")).Should().BeFalse();

            PrivateAddressPermit.Covers(new Uri("http://one.example/")).Should().BeTrue();
        }

        PrivateAddressPermit.Origins.Should().BeEmpty();
    }

    private static readonly Dictionary<string, string[]> Names = new()
    {
        ["private.example"] = ["192.168.1.20", "10.0.0.5"],
        ["both.example"] = ["93.184.216.34", "192.168.1.20"],
        ["public.example"] = ["93.184.216.34"],
        ["silent.example"] = [],
    };

    private static readonly PrivateOrigins Private = new((host, _) =>
        ValueTask.FromResult<IReadOnlyList<IPAddress>>([.. Names[host].Select(IPAddress.Parse)]));

    [Fact]
    public async Task OnlyAnOriginWithAPrivateAddress_IsPicked()
    {
        var picked = await Private.AmongAsync(
            ["http://private.example", "http://both.example", "https://public.example", "http://silent.example", "http://127.0.0.1:1337"],
            CancellationToken.None);

        picked.Should().Equal("http://private.example", "http://both.example", "http://127.0.0.1:1337");
    }
}
