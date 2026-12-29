using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Devices;

[Trait("Category", "Unit")]
public class PatientDeviceHistoryTests
{
    private readonly Mock<IDeviceReattributionService> _reattribution = new();
    private readonly Mock<ISensorSessionInferenceRunner> _inference = new();
    private readonly PatientDeviceHistory _history;

    public PatientDeviceHistoryTests()
    {
        Matches(0);
        var tenants = new SettableTenantAccessor();
        tenants.SetTenant(new TenantContext(Guid.NewGuid(), "one", "One", true, IsDemo: false));
        _history = new PatientDeviceHistory(
            Mock.Of<IDeviceService>(), _reattribution.Object, _inference.Object, tenants, NullLogger<PatientDeviceHistory>.Instance);
    }

    private void Matches(int? updated) =>
        _reattribution
            .Setup(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

    private void InferenceFails() =>
        _inference
            .Setup(i => i.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));

    private static PatientDevice Device(DeviceCategory category, string? serial = null) =>
        new() { Id = Guid.NewGuid(), DeviceCategory = category, SerialNumber = serial };

    [Theory]
    [InlineData(DeviceCategory.CGM, false)]
    [InlineData(DeviceCategory.InsulinPump, true)]
    public async Task ADeviceIsDone_UnlessItsSessionsCouldNotBeInferred(DeviceCategory category, bool done)
    {
        InferenceFails();

        (await _history.ExplainAsync(null, Device(category), CancellationToken.None)).Should().Be(done);

        _reattribution.Verify(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(DeviceCategory.CGM)]
    [InlineData(DeviceCategory.InsulinPump)]
    public async Task ADeviceWhoseRecordsCouldNotBeMatched_IsNotDone(DeviceCategory category)
    {
        Matches(null);

        (await _history.ExplainAsync(null, Device(category), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ADeviceThatExplainsTheSameRecords_IsDoneAtOnce()
    {
        InferenceFails();

        (await _history.ExplainAsync(Device(DeviceCategory.CGM, "s"), Device(DeviceCategory.CGM, "s"), CancellationToken.None)).Should().BeTrue();

        _reattribution.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ACgmWhoseSessionsWereInferred_IsDone() =>
        (await _history.ExplainAsync(null, Device(DeviceCategory.CGM), CancellationToken.None)).Should().BeTrue();
}
