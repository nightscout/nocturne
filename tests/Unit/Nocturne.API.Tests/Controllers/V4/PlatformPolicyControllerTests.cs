using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>A change to the peer policy decides for every site which servers are admitted, so it is audited.</summary>
public class PlatformPolicyControllerTests
{
    private readonly Mock<IPlatformPolicyRepository> _policies = new();
    private readonly Mock<IAuthAuditService> _audit = new();

    private PlatformPolicyController Controller() => new(_policies.Object, _audit.Object)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    [Fact]
    public async Task SettingThePeerPolicyLeavesARowThatSaysWhatItWasAndWhatItIs()
    {
        var update = new PlatformPolicyUpdate(PeerPolicy: PeerPolicy.ListedOnly);
        _policies.Setup(p => p.ChangeAsync(update, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPolicyChange(new PlatformPolicy(), new PlatformPolicy(PeerPolicy: PeerPolicy.ListedOnly)));

        var result = await Controller().SetPolicy(update, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(new PlatformPolicy(PeerPolicy: PeerPolicy.ListedOnly));
        _audit.Verify(a => a.LogInstanceWideAsync(
            AuthAuditEventType.PeerPolicyChanged, true, It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.Is<string>(json => json.Contains("\"from\":\"open\"") && json.Contains("\"to\":\"listed_only\"")
                && json.Contains("\"kind\":\"global\"")),
            It.Is<AuthAuditActor>(actor => actor != null)), Times.Once);
    }

    [Fact]
    public async Task AnUpdateThatDoesNotNameThePeerPolicyLeavesNoPeerRow()
    {
        var update = new PlatformPolicyUpdate(AllowOwnerSlugChange: true);
        _policies.Setup(p => p.ChangeAsync(update, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPolicyChange(new PlatformPolicy(), new PlatformPolicy(true)));

        var result = await Controller().SetPolicy(update, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(new PlatformPolicy(true));
        _audit.Invocations.Should().BeEmpty();
    }
}
