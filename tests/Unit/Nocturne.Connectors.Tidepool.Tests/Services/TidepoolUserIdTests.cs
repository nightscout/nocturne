using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tidepool.Services;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

public class TidepoolUserIdTests
{
    private const string SignedIn = "f7f335c9f2";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("person@example.com")]
    [InlineData("Person Name")]
    [InlineData("JSmith856")]
    [InlineData("f7f335c9f")]
    [InlineData("f7f335c9f2a")]
    [InlineData("g7f335c9f2")]
    public void ASettingThatIsNotATidepoolId_GivesTheSignedInAccount(string? configured) =>
        TidepoolUserId.Resolve(configured, SignedIn, NullLogger.Instance).Should().Be(SignedIn);

    [Theory]
    [InlineData("0123456789", "0123456789")]
    [InlineData("ABCDEF0123", "ABCDEF0123")]
    [InlineData(" 0123456789 ", "0123456789")]
    [InlineData("fbeee15d-48ae-438f-8789-aac423bd8b52", "fbeee15d-48ae-438f-8789-aac423bd8b52")]
    [InlineData(SignedIn, SignedIn)]
    public void ATidepoolIdSetting_IsRead(string configured, string expected) =>
        TidepoolUserId.Resolve(configured, SignedIn, NullLogger.Instance).Should().Be(expected);

    [Fact]
    public void NoSettingAndNoIdFromTheSignIn_GivesNoId() =>
        TidepoolUserId.Resolve("person@example.com", null, NullLogger.Instance).Should().BeNull();
}
