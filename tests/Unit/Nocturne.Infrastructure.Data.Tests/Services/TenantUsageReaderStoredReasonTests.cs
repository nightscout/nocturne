using FluentAssertions;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class TenantUsageReaderStoredReasonTests
{
    [Fact]
    public void NoStoredNameIsNoReason() =>
        TenantUsageReader.StoredReason(null).Should().BeNull();

    [Fact]
    public void AStoredNameIsParsedByName() =>
        TenantUsageReader.StoredReason("SignInFailed").Should().Be(ConnectorSyncReason.SignInFailed);

    [Theory]
    [InlineData("LibreLinkUpFollowsSeveral", ConnectorSyncReason.PatientNotChosen)]
    [InlineData("LibreLinkUpPersonNotFollowed", ConnectorSyncReason.PatientNotFound)]
    [InlineData("EversensePersonNotFollowed", ConnectorSyncReason.PatientNotFound)]
    public void ANameOfAnOlderBuildIsTheReasonThatTookItsPlace(string name, ConnectorSyncReason expected) =>
        TenantUsageReader.StoredReason(name).Should().Be(expected);

    [Theory]
    [InlineData("SomeReasonANewerBuildWrote")]
    [InlineData("9999")]
    [InlineData("")]
    public void ANameThisBuildDoesNotDefineIsAStoredFailure(string name)
    {
        var reason = TenantUsageReader.StoredReason(name);

        reason.Should().Be(ConnectorSyncReason.Failed);
        ConnectorErrorCategory.Classify(isHealthy: true, reason, null).Should().Be(ConnectorErrorCategory.Unknown);
    }
}
