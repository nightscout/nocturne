using FluentAssertions;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Services.Peers;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Peers;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// The enums of the operator's peer settings are read from JSON by converters that also take a
/// number, so a value outside the enum is refused here before it is stored.
/// </summary>
public class PeerRequestValidatorTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData(PeerPolicy.Open, true)]
    [InlineData(PeerPolicy.ListedOnly, true)]
    [InlineData(PeerPolicy.Off, true)]
    [InlineData((PeerPolicy)7, false)]
    [InlineData((PeerPolicy)(-1), false)]
    public void APeerPolicyOutsideTheEnumIsRefused(PeerPolicy? policy, bool valid) =>
        new PlatformPolicyUpdateValidator().Validate(new PlatformPolicyUpdate(PeerPolicy: policy)).IsValid.Should().Be(valid);

    [Theory]
    [InlineData("https://person.example", PeerAddressDisposition.Listed, true)]
    [InlineData("https://person.example", PeerAddressDisposition.Blocked, true)]
    [InlineData("https://person.example", (PeerAddressDisposition)7, false)]
    [InlineData("", PeerAddressDisposition.Blocked, false)]
    public void AnAddressRuleNeedsAnAddressAndADispositionInsideTheEnum(string address, PeerAddressDisposition disposition, bool valid) =>
        new UpsertPeerAddressRuleRequestValidator()
            .Validate(new UpsertPeerAddressRuleRequest(address, disposition)).IsValid.Should().Be(valid);

    [Fact]
    public void AnAddressLongerThanItsColumnIsRefused() =>
        new UpsertPeerAddressRuleRequestValidator()
            .Validate(new UpsertPeerAddressRuleRequest(
                "https://" + new string('a', PeerAddress.MaxLength), PeerAddressDisposition.Blocked))
            .IsValid.Should().BeFalse();

    /// <summary>A key id, and the ways a copy of one goes wrong: cut off, padded, spaced, or not base64url.</summary>
    public static TheoryData<string, bool> KeyIds()
    {
        var keyId = PeerJws.GenerateKey().PublicKey.Kid;
        return new()
        {
            { keyId, true },
            { "", false },
            { keyId[..^1], false },
            { keyId + "=", false },
            { " " + keyId[1..], false },
            { keyId[..^1] + " ", false },
            { "+" + keyId[1..], false },
            // The last character of 32 bytes carries two bits that are zero in the one true form.
            { keyId[..^1] + "B", false },
        };
    }

    [Theory]
    [MemberData(nameof(KeyIds))]
    public void AKeyBlockAndAReinstatementTakeOnlyTheExactShapeOfAKeyId(string keyId, bool valid)
    {
        PeerJws.IsKeyId(keyId).Should().Be(valid);
        new UpsertPeerKeyBlockRequestValidator().Validate(new UpsertPeerKeyBlockRequest(keyId)).IsValid.Should().Be(valid);
        new ReinstatePeerRequestValidator().Validate(new ReinstatePeerRequest([keyId])).IsValid.Should().Be(valid);
    }

    [Fact]
    public void AReinstatementNamesTheKeysItAccepts()
    {
        var validator = new ReinstatePeerRequestValidator();
        var keyId = new string('k', PeerJws.KeyIdLength);

        validator.Validate(new ReinstatePeerRequest([keyId])).IsValid.Should().BeTrue();
        validator.Validate(new ReinstatePeerRequest([])).IsValid.Should().BeFalse();
        validator.Validate(new ReinstatePeerRequest([""])).IsValid.Should().BeFalse();
        validator.Validate(new ReinstatePeerRequest([keyId + "k"])).IsValid.Should().BeFalse();
        validator.Validate(new ReinstatePeerRequest(
                Enumerable.Repeat(keyId, PeerIdentityDocumentCheck.MaxKeys + 1).ToList()))
            .IsValid.Should().BeFalse();
    }
}
