using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

[Trait("Category", "Unit")]
public class PrimaryCgmTests
{
    /// <summary>23:00 on 24 December in UTC, and 09:30 on the 25th in Adelaide.</summary>
    private static readonly DateTime Now = new(2026, 12, 24, 23, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly LocalToday = new(2026, 12, 25);

    private readonly Mock<IPatientDeviceRepository> _devices = new();
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();
    private readonly CategoryReadContext _reader = new();
    private readonly List<PatientDevice> _all = [];

    private PrimaryCgm Sut()
    {
        _devices.Setup(d => d.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_all);
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("Australia/Adelaide");
        var timelines = DeviceDateClockDoubles.Timelines([]);
        var shareClock = new ShareClockDouble(therapy.Object, timelines);
        var member = new CategoryReadContext();
        var services = new ServiceCollection();
        services.AddSingleton(_canonical.Object);
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped<ICategoryReadContext>(_ => new CategoryReadContext());
        services.AddScoped<IPrimaryCgm>(sp => Build(sp, sp.GetRequiredService<ICategoryReadContext>()));
        return Build(services.BuildServiceProvider(), _reader);

        PrimaryCgm Build(IServiceProvider provider, ICategoryReadContext reader) => new(
            _devices.Object,
            new DeviceDateClockResolver(
                timelines, new TenantClockResolver(therapy.Object, member, shareClock, NullLogger<TenantClockResolver>.Instance),
                member, shareClock),
            reader,
            SettableTenantAccessor.Resolved(Guid.NewGuid()),
            provider,
            new FakeTimeProvider(new DateTimeOffset(Now)));
    }

    private PatientDevice Device(
        DeviceCategory category = DeviceCategory.CGM, bool current = true, DateOnly? start = null, DateOnly? end = null)
    {
        var device = new PatientDevice
        {
            Id = Guid.NewGuid(),
            DeviceCategory = category,
            Model = "Dexcom G7",
            IsCurrent = current,
            StartDate = start,
            EndDate = end,
        };
        _all.Add(device);
        return device;
    }

    private PatientDevice Named(PatientDevice device, bool deleted = false)
    {
        if (deleted) _all.Remove(device);
        _devices.Setup(d => d.GetNamedPrimaryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NamedPrimaryCgm(device, deleted));
        return device;
    }

    private void Sends() =>
        _canonical.Setup(c => c.GetPrimaryAsync(Now, It.IsAny<CancellationToken>())).ReturnsAsync(new SensorGlucose { Mgdl = 84 });

    public static TheoryData<int?, int?, bool> Windows => new()
    {
        { null, null, true },
        { -30, null, true },
        { 0, 0, true },
        { null, 1, true },
        { null, -1, false },
        { 1, null, false },
        { null, -30, false },
        { 30, null, false },
    };

    /// <summary>The dates are the wearer's days, which here are one ahead of the UTC day.</summary>
    [Theory]
    [MemberData(nameof(Windows))]
    public async Task InUse_IsJudgedOnTheWearersDay(int? startsIn, int? endsIn, bool inUse)
    {
        DateOnly? Day(int? offset) => offset is { } days ? LocalToday.AddDays(days) : null;
        var device = Named(Device(start: Day(startsIn), end: Day(endsIn)));

        (await Sut().InUseAsync(CancellationToken.None)).Should().Be(inUse ? device.Id : null);
    }

    [Fact]
    public async Task InUse_IsNullForNoName_ADeletedDevice_OneThatIsNotCurrent_AndOneThatIsNoCgm()
    {
        (await Sut().InUseAsync(CancellationToken.None)).Should().BeNull();
        Named(Device(), deleted: true);
        (await Sut().InUseAsync(CancellationToken.None)).Should().BeNull();
        Named(Device(current: false));
        (await Sut().InUseAsync(CancellationToken.None)).Should().BeNull();
        Named(Device(DeviceCategory.InsulinPump));
        (await Sut().InUseAsync(CancellationToken.None)).Should().BeNull();
    }

    /// <summary>A share may not read the devices, so the id is read in a scope that is no share.</summary>
    [Fact]
    public async Task InUse_ForAShare_IsReadAsNoOne()
    {
        var device = Named(Device());
        _reader.MarkShare();

        (await Sut().InUseAsync(CancellationToken.None)).Should().Be(device.Id);
    }

    [Theory]
    [InlineData(true, PrimaryCgmState.Sending)]
    [InlineData(false, PrimaryCgmState.NotSending)]
    public async Task TheStatus_SaysWhetherTheNamedCgmSends(bool sends, PrimaryCgmState state)
    {
        var other = Device();
        var device = Named(Device());
        Device(DeviceCategory.InsulinPump);
        if (sends) Sends();

        var status = await Sut().GetStatusAsync(CancellationToken.None);

        status.Should().BeEquivalentTo(new PrimaryCgmStatus
        {
            State = state,
            PatientDeviceId = device.Id,
            Name = "Dexcom G7",
            CgmsInUse = [other.Id, device.Id],
        });
        ((await Sut().GetNoticeAsync(CancellationToken.None)) is null).Should().Be(sends);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANamedCgmThatEndedOrWasDeleted_AsksWhichFollows_OnlyWhileAnotherIsInUse(bool deleted)
    {
        Sends();
        Named(Device(end: LocalToday.AddDays(-1)), deleted);
        (await Sut().GetStatusAsync(CancellationToken.None)).State.Should().Be(PrimaryCgmState.NotInUse);
        (await Sut().GetNoticeAsync(CancellationToken.None)).Should().BeNull();

        Device();
        (await Sut().GetNoticeAsync(CancellationToken.None))!.State.Should().Be(PrimaryCgmState.NotInUse);
    }

    [Fact]
    public async Task WithNoneNamed_TheStatusListsTheCgmsAndThereIsNoNotice()
    {
        var device = Device();

        (await Sut().GetStatusAsync(CancellationToken.None))
            .Should().BeEquivalentTo(new PrimaryCgmStatus { State = PrimaryCgmState.None, CgmsInUse = [device.Id] });
        (await Sut().GetNoticeAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task OnlyACgmInUse_CanBeNamed()
    {
        var device = Device();
        var ended = Device(end: LocalToday.AddDays(-1));
        var pump = Device(DeviceCategory.InsulinPump);

        foreach (var refused in new[] { ended.Id, pump.Id, Guid.NewGuid() })
            (await Sut().NameAsync(refused, WriteOrigin.Live, CancellationToken.None)).Should().BeFalse();
        _devices.Verify(d => d.NamePrimaryAsync(It.IsAny<Guid?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);

        (await Sut().NameAsync(device.Id, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();
        (await Sut().NameAsync(null, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();
        _devices.Verify(d => d.NamePrimaryAsync(device.Id, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _devices.Verify(d => d.NamePrimaryAsync(null, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeepFirst_MovesTheNamedCgmOnlyWhileItIsInUse(bool inUse)
    {
        var device = Named(Device(current: inUse));

        await Sut().KeepFirstAsync(WriteOrigin.Live, CancellationToken.None);

        _devices.Verify(d => d.MoveFirstAsync(device.Id, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            inUse ? Times.Once : Times.Never);
    }
}
