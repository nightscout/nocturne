using FluentAssertions;
using Nocturne.Connectors.Tidepool.Services;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

public class TidepoolUserIdTests
{
    private const string SignedIn = "f7f335c9f2";
    private static readonly string?[] OwnNames = ["person@example.com", "jsmith856", null, ""];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("person@example.com")]
    [InlineData(" JSmith856 ")]
    public void NoSettingOrTheAccountsOwnName_GivesTheSignedInAccount(string? configured) =>
        TidepoolUserId.Resolve(configured, SignedIn, OwnNames).Should().Be((SignedIn, true));

    [Theory]
    [InlineData("other@example.com")]
    [InlineData("Person Name")]
    [InlineData("f7f335c9f")]
    [InlineData("f7f335c9f2a")]
    [InlineData("g7f335c9f2")]
    public void ASettingThatNamesNobody_GivesNoId(string configured) =>
        TidepoolUserId.Resolve(configured, SignedIn, OwnNames).Should().Be((null, false));

    [Theory]
    [InlineData("0123456789", "0123456789")]
    [InlineData("ABCDEF0123", "ABCDEF0123")]
    [InlineData(" 0123456789 ", "0123456789")]
    [InlineData("fbeee15d-48ae-438f-8789-aac423bd8b52", "fbeee15d-48ae-438f-8789-aac423bd8b52")]
    [InlineData(SignedIn, SignedIn)]
    public void ATidepoolIdSetting_IsRead(string configured, string expected) =>
        TidepoolUserId.Resolve(configured, SignedIn, OwnNames).Should().Be((expected, true));

    [Fact]
    public void TheAccountsOwnNameAndNoIdFromTheSignIn_GivesNoId() =>
        TidepoolUserId.Resolve("person@example.com", null, OwnNames).Should().Be((null, true));
}
