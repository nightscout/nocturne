using FluentAssertions;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

[Trait("Category", "Unit")]
public class ServerOriginTests
{
    [Theory]
    [InlineData("https://one.example", "https://one.example/")]
    [InlineData("https://one.example", "https://ONE.example")]
    [InlineData("https://one.example", "HTTPS://one.example:443/path")]
    [InlineData("http://one.example:80", " http://one.example ")]
    [InlineData("http://localhost:1610", "http://localhost:1610/")]
    public void The_same_scheme_host_and_port_is_the_same_server(string first, string second)
    {
        ServerOrigin.Same(first, second).Should().BeTrue();
        ServerOrigin.Same(second, first).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://one.example", "http://one.example")]
    [InlineData("https://one.example", "https://one.example:8443")]
    [InlineData("https://one.example", "https://two.example")]
    [InlineData("https://one.example", "https://one.example.two.example")]
    [InlineData("https://one.example", "https://one.example@two.example")]
    [InlineData("https://one.example", "one.example")]
    [InlineData("https://one.example", "")]
    [InlineData("https://one.example", null)]
    [InlineData("one.example", "one.example")]
    [InlineData("/one", "/one")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Anything_else_is_not(string? first, string? second)
    {
        ServerOrigin.Same(first, second).Should().BeFalse();
        ServerOrigin.Same(second, first).Should().BeFalse();
    }
}
