using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Peers;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// When this server has no identity to give. The key store is over a factory that refuses every
/// call, so a document that should not exist is also one no key was made for.
/// </summary>
public class PeerIdentityTests
{
    private static PeerIdentity Identity(string baseDomain, PeerPolicy policy = PeerPolicy.Open)
    {
        var policies = new Mock<IPlatformPolicyRepository>();
        policies.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPolicy(PeerPolicy: policy));

        return new PeerIdentity(
            Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }),
            policies.Object,
            new PeerSigningKeyStore(
                new Mock<INocturneDbContextFactory>(MockBehavior.Strict).Object,
                new EphemeralDataProtectionProvider(),
                TimeProvider.System));
    }

    [Theory]
    [InlineData("nocturne.example", "https://nocturne.example")]
    [InlineData("Nocturne.Example:8443", "https://nocturne.example:8443")]
    [InlineData("nocturne.example:443", "https://nocturne.example")]
    public void TheAddressIsTheConfiguredBaseDomain(string baseDomain, string expected) =>
        Identity(baseDomain).Address.Should().Be(expected);

    [Fact]
    public async Task AServerWithNoConfiguredAddressHasNoAddressAndNoDocument()
    {
        var identity = Identity("");

        identity.Address.Should().BeNull();
        (await identity.GetDocumentAsync(CancellationToken.None)).Should().BeNull();
        (await new PeerIdentityController(identity).GetIdentity(CancellationToken.None))
            .Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task AServerWhoseOperatorTurnedPeersOffHasNoDocument()
    {
        var identity = Identity("nocturne.example", PeerPolicy.Off);

        (await identity.GetDocumentAsync(CancellationToken.None)).Should().BeNull();
        (await new PeerIdentityController(identity).GetIdentity(CancellationToken.None))
            .Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public void TheDocumentIsRoutedWhereTheProtocolSaysItIs()
    {
        var route = typeof(PeerIdentityController)
            .GetCustomAttributes(typeof(RouteAttribute), inherit: false)
            .Cast<RouteAttribute>()
            .Single();

        ("/" + route.Template).Should().Be(PeerProtocol.IdentityDocumentPath);
    }
}
