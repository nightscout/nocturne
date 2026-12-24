using FluentAssertions;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

[Trait("Category", "Unit")]
public sealed class ProfileActivationSourceTests
{
    [Theory]
    [InlineData(null, "", "xdrip-js://rig", "xdrip-js://rig")]
    [InlineData(null, null, "xdrip-js://rig", "xdrip-js://rig")]
    [InlineData(null, "Trio", "trio", "Trio")]
    [InlineData("dexcom-connector", "", "x", "dexcom-connector")]
    [InlineData(null, "", null, "")]
    public void An_empty_app_is_read_as_absent(string? dataSource, string? app, string? enteredBy, string expected) =>
        ProfileActivationSource.KeyOf(dataSource, app, enteredBy).Should().Be(expected);

    /// <summary>AAPS names itself in <c>app</c> over v3 and in <c>enteredBy</c> over v1.</summary>
    [Fact]
    public void Aaps_IsOneSource_OverV1AndV3() =>
        ProfileActivationSource.KeyOf(null, null, "openaps://AndroidAPS").Should().Be(ProfileActivationSource.KeyOf(null, "AAPS", "phone"));

    [Theory]
    [InlineData(null, "Trio", null, ProfileActivationOrigin.Uploader)]
    [InlineData(null, "loop://iPhone", null, ProfileActivationOrigin.Uploader)]
    [InlineData("AAPS", null, null, ProfileActivationOrigin.Uploader)]
    [InlineData(null, "Mum", "Weekday", ProfileActivationOrigin.Uploader)]
    [InlineData(null, "Mum", null, ProfileActivationOrigin.User)]
    [InlineData(null, null, null, ProfileActivationOrigin.User)]
    public void ASwitch_IsAPersonsUnlessAnUploaderSentIt(string? app, string? enteredBy, string? originalProfileName, ProfileActivationOrigin origin) =>
        ProfileActivationSource.OriginOf(app, enteredBy, originalProfileName).Should().Be(origin);

    [Theory]
    [InlineData(2.0, 7_200_000)]
    [InlineData(-1.5, -5_400_000)]
    public void AConnectorsTimeshift_IsInHours(double hours, long milliseconds) =>
        ConnectorProfileActivations.FromSpan(new StateSpan
        {
            StartTimestamp = DateTime.UnixEpoch,
            Metadata = new Dictionary<string, object> { ["timeshift"] = hours, ["timeshiftUnit"] = "h" },
        }).TimeshiftMs.Should().Be(milliseconds);
}
