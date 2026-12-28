using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Devices;

/// <summary>A device that was not given its records stays listed until it is, by its writer first and by the job after.</summary>
[Trait("Category", "Unit")]
public sealed class PatientDeviceHistoryTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly Mock<IDeviceReattributionService> _reattribution = new();
    private readonly Mock<ISensorSessionInferenceRunner> _inference = new();
    private readonly PatientDeviceRepository _devices;
    private readonly PatientDeviceHistory _history;

    public PatientDeviceHistoryTests()
    {
        Matches(_ => Task.FromResult<int?>(0));
        _devices = new PatientDeviceRepository(
            new SuppliedContextFactory(_db.CreateContext), NullLogger<PatientDeviceRepository>.Instance, _clock);
        _history = new PatientDeviceHistory(
            Mock.Of<IDeviceService>(), _devices, _reattribution.Object, _inference.Object,
            new SettableTenantAccessor(new TenantContext(Tenant, "one", "One", true, IsDemo: false)), _clock,
            NullLogger<PatientDeviceHistory>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private void Matches(Func<PatientDevice, Task<int?>> outcome) =>
        _reattribution
            .Setup(r => r.ReattributeForDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .Returns((PatientDevice device, CancellationToken _) => outcome(device));

    private void Infers(Func<Task> outcome) =>
        _inference
            .Setup(i => i.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns(outcome);

    private Task<PatientDevice> AddAsync(DeviceCategory category = DeviceCategory.CGM, string? serial = null) =>
        _devices.CreateAsync(
            new PatientDevice { DeviceCategory = category, Manufacturer = "Dexcom", Model = "G7", SerialNumber = serial }, WriteOrigin.Live);

    private async Task<List<Guid>> LeftAsync() => [.. (await _devices.GetUnexplainedAsync()).Select(device => device.Device.Id)];

    private List<Guid> GoneThrough() => [.. _reattribution.Invocations.Select(call => ((PatientDevice)call.Arguments[0]!).Id)];

    [Theory]
    [InlineData(DeviceCategory.CGM)]
    [InlineData(DeviceCategory.InsulinPump)]
    public async Task ADeviceWithItsRecordsAndSessions_IsDoneOnce(DeviceCategory category)
    {
        var device = await AddAsync(category);

        await _history.ExplainWrittenAsync(CancellationToken.None);
        await _history.ExplainWrittenAsync(CancellationToken.None);

        GoneThrough().Should().Equal(device.Id);
        _inference.Invocations.Should().ContainSingle();
        (await LeftAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("unmatched")]
    [InlineData("store")]
    [InlineData("sessions")]
    public async Task ADeviceThatFails_IsLeftToTheJob_AndTheNextOneIsStillGivenItsRecords(string failure)
    {
        var (first, second) = (await AddAsync(serial: "1"), await AddAsync(serial: "2"));
        var failing = true;
        Matches(device => !failing || device.Id != first.Id ? Task.FromResult<int?>(1)
            : failure == "unmatched" ? Task.FromResult<int?>(null)
            : failure == "store" ? Task.FromException<int?>(new DbUpdateException("down"))
            : Task.FromResult<int?>(1));
        var inferred = 0;
        Infers(() => failure == "sessions" && ++inferred == 1 ? Task.FromException(new InvalidOperationException("down")) : Task.CompletedTask);

        await _history.ExplainWrittenAsync(CancellationToken.None);

        GoneThrough().Should().BeEquivalentTo([first.Id, second.Id]);
        (await LeftAsync()).Should().ContainSingle();

        failing = false;
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);
        (await _history.ExplainOverdueAsync(CancellationToken.None)).Should().BeTrue();
        (await LeftAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceThatFailsInTheJob_FailsItsRun_OnceEveryDeviceWasGoneThrough()
    {
        var (first, second) = (await AddAsync(serial: "1"), await AddAsync(serial: "2"));
        Matches(device => Task.FromResult<int?>(device.Id == first.Id ? null : 1));
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);

        var run = () => _history.ExplainOverdueAsync(CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
        GoneThrough().Should().BeEquivalentTo([first.Id, second.Id]);
        (await LeftAsync()).Should().Equal(first.Id);
    }

    /// <summary>A connector writes its devices one after another, and one gone through before the last is stored could take its records.</summary>
    [Fact]
    public async Task TheJob_LeavesADeviceWrittenJustNowToItsWriter()
    {
        await AddAsync();
        _clock.Advance(IPatientDeviceRepository.ExplainDelay - TimeSpan.FromSeconds(1));

        (await _history.ExplainOverdueAsync(CancellationToken.None)).Should().BeFalse("it has to look again");

        GoneThrough().Should().BeEmpty();
    }

    /// <summary>A connector publishes its devices at each sync, which would try a failing one far more often than the job does.</summary>
    [Fact]
    public async Task AWriter_LeavesADeviceOfAnEarlierWriteToTheJob()
    {
        await AddAsync();
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);

        await _history.ExplainWrittenAsync(CancellationToken.None);

        GoneThrough().Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceChangedWhileItIsGoneThrough_IsGoneThroughAgain()
    {
        var device = await AddAsync();
        Matches(async read =>
        {
            Matches(_ => Task.FromResult<int?>(0));
            _clock.Advance(TimeSpan.FromSeconds(1));
            read.SerialNumber = "changed";
            await _devices.UpdateAsync(read.Id, read, WriteOrigin.Live);
            return 0;
        });

        await _history.ExplainWrittenAsync(CancellationToken.None);
        (await LeftAsync()).Should().Equal(device.Id);

        await _history.ExplainWrittenAsync(CancellationToken.None);
        (await LeftAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ACanceledWriter_LeavesItsDevice()
    {
        var device = await AddAsync();
        using var canceled = new CancellationTokenSource();
        Matches(async _ =>
        {
            await canceled.CancelAsync();
            throw new OperationCanceledException(canceled.Token);
        });

        var explain = () => _history.ExplainWrittenAsync(canceled.Token);

        await explain.Should().ThrowAsync<OperationCanceledException>();
        (await LeftAsync()).Should().Equal(device.Id);
    }
}
