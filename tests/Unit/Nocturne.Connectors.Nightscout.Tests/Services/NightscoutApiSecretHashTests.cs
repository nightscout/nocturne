using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// The <c>api-secret</c> header Nightscout compares against the SHA-1 of its own secret, as lowercase hex.
/// </summary>
public class NightscoutApiSecretHashTests
{
    /// <summary>One secret has only hex digits and one has the 40 characters of a hash, but neither has both.</summary>
    [Theory]
    [InlineData("secret", "e5e9fa1ba31ecd1ae84f75caaa474f3a663f05f4")]
    [InlineData("123456789012", "8d993ccdf628e26e170a949ee2a3870455dbd8fa")]
    [InlineData("a feed for the bed side tablet in may 26", "3b4c5a0b2d1c08c33a5200575f9f7aa003a49d10")]
    public void A_plain_secret_is_sent_as_its_lowercase_sha1(string secret, string sent)
    {
        NightscoutConnectorService.ComputeApiSecretHash(secret).Should().Be(sent);
    }

    [Fact]
    public void A_secret_already_hashed_is_sent_lowercased_not_hashed_again()
    {
        NightscoutConnectorService.ComputeApiSecretHash("E5E9FA1BA31ECD1AE84F75CAAA474F3A663F05F4")
            .Should().Be("e5e9fa1ba31ecd1ae84f75caaa474f3a663f05f4");
    }
}
