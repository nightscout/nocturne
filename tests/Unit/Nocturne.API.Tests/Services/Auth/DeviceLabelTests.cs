using FluentAssertions;
using Nocturne.API.Services.Auth;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class DeviceLabelTests
{
    [Fact]
    public void An_unrecognised_user_agent_cut_to_the_limit_never_ends_on_half_a_surrogate_pair()
    {
        var userAgent = new string('x', 254) + "\U0001F600tail";

        DeviceLabel.FromUserAgent(userAgent).Should().Be(new string('x', 254));
    }
}
