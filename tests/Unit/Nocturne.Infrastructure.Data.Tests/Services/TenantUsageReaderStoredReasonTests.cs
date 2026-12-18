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
