using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Multitenancy;

namespace Nocturne.API.Tests.Multitenancy;

public sealed class BaseDomainOptionsWrappedHostTests
{
    [Theory]
    [InlineData("nocturne.run", "wrapped.nocturne.run", true)]
    [InlineData("nocturne.run", "WRAPPED.nocturne.run", true)]
    [InlineData("localhost:1612", "wrapped.localhost:1612", true)]
    [InlineData("nocturne.run", "acme.nocturne.run", false)]
    [InlineData("nocturne.run", "nocturne.run", false)]
    [InlineData("nocturne.run", "token.share.nocturne.run", false)]
    [InlineData("nocturne.run", "wrapped.other.example", false)]
    [InlineData("nocturne.run", "", false)]
    [InlineData("", "wrapped.nocturne.run", false)]
    public void OnlyTheWrappedLabelOfTheBaseDomainIsTheWrappedHost(string baseDomain, string host, bool expected)
    {
        var options = new BaseDomainOptions { BaseDomain = baseDomain };

        options.IsWrappedHost(new HostString(host)).Should().Be(expected);
    }
}
