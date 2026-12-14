using FluentAssertions;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

[Trait("Category", "Unit")]
public class PasskeyInvalidationTests
{
    [Fact]
    public void RegeneratingRecoveryCodes_RefreshesTheRecoveryStatus()
    {
        RemoteAttributes.Command<PasskeyController>(nameof(PasskeyController.RegenerateRecoveryCodes))
            .Invalidates.Should()
            .Contain(nameof(PasskeyController.GetRecoveryStatus));
    }

    [Fact]
    public void RegisteringAPasskey_RefreshesTheCredentialList()
    {
        RemoteAttributes.Command<PasskeyController>(nameof(PasskeyController.RegisterComplete))
            .Invalidates.Should()
            .Contain(nameof(PasskeyController.ListCredentials));
    }
}
