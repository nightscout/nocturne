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
using Nocturne.Infrastructure.Data.Services;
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
    private readonly CategoryReadContext _reader = new();
    private readonly PatientDeviceRepository _devices;
    private readonly PatientDeviceHistory _history;

    /// <summary>The job reads as no one, whatever its writer was limited to.</summary>
    private readonly PatientDeviceHistory _job;

    public PatientDeviceHistoryTests()
    {
        Matches(_ => Task.FromResult<int?>(0));
        _devices = new PatientDeviceRepository(
            new SuppliedContextFactory(_db.CreateContext), NullLogger<PatientDeviceRepository>.Instance, _clock);
        _history = History(_reader);
        _job = History(new CategoryReadContext());
    }

    public void Dispose() => _db.Dispose();

    private PatientDeviceHistory History(CategoryReadContext reader) => new(
        Mock.Of<IDeviceService>(), _devices, _reattribution.Object, _inference.Object,
        new SettableTenantAccessor(new TenantContext(Tenant, "one", "One", true, IsDemo: false)), reader, _clock,
        NullLogger<PatientDeviceHistory>.Instance);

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

    /// <summary>What a writer does once it stored every device the tenant has.</summary>
    private async Task WriteAsync() =>
        await _history.ExplainWrittenAsync([.. (await _devices.GetAllAsync()).Select(device => device.Id)], CancellationToken.None);

    private async Task<List<Guid>> LeftAsync() => [.. (await _devices.GetUnexplainedAsync()).Select(device => device.Device.Id)];

    private List<Guid> GoneThrough() => [.. _reattribution.Invocations.Select(call => ((PatientDevice)call.Arguments[0]!).Id)];

    [Theory]
    [InlineData(DeviceCategory.CGM)]
    [InlineData(DeviceCategory.InsulinPump)]
    public async Task ADeviceWithItsRecordsAndSessions_IsDoneOnce(DeviceCategory category)
    {
        var device = await AddAsync(category);

        await WriteAsync();
        await WriteAsync();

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

        await WriteAsync();

        GoneThrough().Should().BeEquivalentTo([first.Id, second.Id]);
        (await LeftAsync()).Should().ContainSingle();

        failing = false;
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);
        (await _job.ExplainOverdueAsync(CancellationToken.None)).Should().BeNull();
        (await LeftAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceThatFailsInTheJob_FailsItsRun_OnceEveryDeviceWasGoneThrough()
    {
        var (first, second) = (await AddAsync(serial: "1"), await AddAsync(serial: "2"));
        Matches(device => Task.FromResult<int?>(device.Id == first.Id ? null : 1));
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);

        var run = () => _job.ExplainOverdueAsync(CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
        GoneThrough().Should().BeEquivalentTo([first.Id, second.Id]);
        (await LeftAsync()).Should().Equal(first.Id);
    }

    /// <summary>A connector writes its devices one after another, and one gone through before the last is stored could take its records.</summary>
    [Fact]
    public async Task TheJob_LeavesADeviceWrittenJustNowToItsWriter()
    {
        await AddAsync();
        var due = _clock.GetUtcNow() + IPatientDeviceRepository.ExplainDelay;
        _clock.Advance(IPatientDeviceRepository.ExplainDelay - TimeSpan.FromSeconds(1));

        (await _job.ExplainOverdueAsync(CancellationToken.None)).Should().Be(due);

        GoneThrough().Should().BeEmpty();
    }

    /// <summary>A connector publishes its devices at each sync, which would try a failing one far more often than the job does.</summary>
    [Fact]
    public async Task AWriter_LeavesADeviceOfAnEarlierWriteToTheJob()
    {
        await AddAsync();
        _clock.Advance(IPatientDeviceRepository.ExplainDelay);

        await WriteAsync();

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

        await WriteAsync();
        (await LeftAsync()).Should().Equal(device.Id);

        await WriteAsync();
        (await LeftAsync()).Should().BeEmpty();
    }

    /// <summary>Another writer can still have a device to store that shares records with the ones it stored.</summary>
    [Fact]
    public async Task AWriter_LeavesTheDevicesOfAnotherOneAlone()
    {
        var (own, others) = (await AddAsync(serial: "1"), await AddAsync(serial: "2"));

        await _history.ExplainWrittenAsync([own.Id], CancellationToken.None);

        GoneThrough().Should().Equal(own.Id);
        (await LeftAsync()).Should().Equal(others.Id);
    }

    [Fact]
    public async Task AWriterThatReadsOnlyTheLastDay_LeavesTheOlderRecordsToTheJob()
    {
        var device = await AddAsync();
        _reader.ClampMemberHistory();

        await WriteAsync();

        GoneThrough().Should().Equal(device.Id);
        (await LeftAsync()).Should().Equal(device.Id);
    }

    public static TheoryData<bool, string> Ends
    {
        get
        {
            var data = new TheoryData<bool, string>();
            foreach (var end in new[] { "done", "last day only", "unmatched", "canceled" })
            {
                data.Add(false, end);
                data.Add(true, end);
            }

            return data;
        }
    }

    /// <summary>What was inferred after the other writer had finished would otherwise stay for a device that no longer explains it.</summary>
    [Theory]
    [MemberData(nameof(Ends))]
    public async Task ADeviceThatAnotherWriterFinishedMeanwhile_IsListedAgain(bool deleted, string end)
    {
        var device = await AddAsync();
        using var canceled = new CancellationTokenSource();
        if (end == "last day only")
            _reader.ClampMemberHistory();
        var work = new Mock<ISensorSessionInferenceService>();
        _inference
            .Setup(i => i.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns((TenantContext _, Func<ISensorSessionInferenceService, CancellationToken, Task> run, CancellationToken ct) => run(work.Object, ct));
        Matches(async read =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            read.EndDate = new DateOnly(2026, 4, 1);
            await _devices.UpdateAsync(read.Id, read, WriteOrigin.Live);
            await _devices.MarkExplainedAsync((await _devices.GetUnexplainedAsync()).Single());
            if (deleted)
            {
                await _devices.DeleteAsync(read.Id, WriteOrigin.Live);
                await _devices.MarkExplainedAsync((await _devices.GetUnexplainedAsync()).Single());
            }

            if (end == "canceled")
            {
                await canceled.CancelAsync();
                throw new OperationCanceledException(canceled.Token);
            }

            return end == "unmatched" ? null : 0;
        });

        var explain = () => _history.ExplainWrittenAsync([device.Id], canceled.Token);
        if (end == "canceled")
            await explain.Should().ThrowAsync<OperationCanceledException>();
        else
            await explain();

        (await LeftAsync()).Should().Equal(device.Id);

        _clock.Advance(IPatientDeviceRepository.ExplainDelay);
        Matches(_ => Task.FromResult<int?>(0));
        work.Invocations.Clear();
        (await _job.ExplainOverdueAsync(CancellationToken.None)).Should().BeNull();
        work.Verify(i => i.ForgetDeviceAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()), deleted ? Times.Once : Times.Never);
        work.Verify(i => i.InferHistoryAsync(It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()), deleted ? Times.Never : Times.Once);
    }

    /// <summary>The job starts on it at that time, and two runs side by side would each make the other's do over.</summary>
    [Fact]
    public async Task AWriter_StopsWhenItsNextDeviceHasBecomeTheJobs()
    {
        await AddAsync(serial: "1");
        await AddAsync(serial: "2");
        Matches(_ =>
        {
            _clock.Advance(IPatientDeviceRepository.ExplainDelay);
            return Task.FromResult<int?>(0);
        });

        await WriteAsync();

        GoneThrough().Should().ContainSingle();
        (await LeftAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ADeviceChangedBeforeItsTurn_IsLeftToTheWriterThatChangedIt()
    {
        await AddAsync(serial: "1");
        await AddAsync(serial: "2");
        Matches(async current =>
        {
            Matches(_ => Task.FromResult<int?>(0));
            _clock.Advance(TimeSpan.FromSeconds(1));
            var other = (await _devices.GetAllAsync()).Single(d => d.Id != current.Id);
            other.SerialNumber = "3";
            await _devices.UpdateAsync(other.Id, other, WriteOrigin.Live);
            return 0;
        });

        await WriteAsync();

        GoneThrough().Should().ContainSingle();
        (await LeftAsync()).Should().ContainSingle();
    }

    /// <summary>The writer takes the sessions back at once, and the job once more, for a pass that read the device before the delete.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedDevice_LosesItsSessionsAtOnce_AndIsGivenNoRecords(bool writerFails)
    {
        var device = await AddAsync();
        await WriteAsync();
        _reattribution.Invocations.Clear();
        await _devices.DeleteAsync(device.Id, WriteOrigin.Live);
        var forgotten = 0;
        var work = new Mock<ISensorSessionInferenceService>(MockBehavior.Strict);
        work.Setup(i => i.ForgetDeviceAsync(It.Is<PatientDevice>(d => d.Id == device.Id), It.IsAny<CancellationToken>()))
            .Returns(() => ++forgotten == 1 && writerFails ? Task.FromException(new InvalidOperationException("down")) : Task.CompletedTask);
        _inference
            .Setup(i => i.RunAsync(
                It.IsAny<TenantContext>(), It.IsAny<Func<ISensorSessionInferenceService, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns((TenantContext _, Func<ISensorSessionInferenceService, CancellationToken, Task> run, CancellationToken ct) => run(work.Object, ct));

        await _history.ExplainWrittenAsync([device.Id], CancellationToken.None);
        forgotten.Should().Be(1);
        (await LeftAsync()).Should().Equal(device.Id);

        _clock.Advance(IPatientDeviceRepository.ExplainDelay);
        (await _job.ExplainOverdueAsync(CancellationToken.None)).Should().BeNull();
        forgotten.Should().Be(2);
        (await LeftAsync()).Should().BeEmpty();
        GoneThrough().Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceDeletedBeforeItsTurn_IsNotGoneThrough()
    {
        var (first, second) = (await AddAsync(serial: "1"), await AddAsync(serial: "2"));
        Matches(async current =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await _devices.DeleteAsync(current.Id == first.Id ? second.Id : first.Id, WriteOrigin.Live);
            return 0;
        });

        await WriteAsync();

        GoneThrough().Should().ContainSingle();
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

        var explain = () => _history.ExplainWrittenAsync([device.Id], canceled.Token);

        await explain.Should().ThrowAsync<OperationCanceledException>();
        (await LeftAsync()).Should().Equal(device.Id);
    }
}
