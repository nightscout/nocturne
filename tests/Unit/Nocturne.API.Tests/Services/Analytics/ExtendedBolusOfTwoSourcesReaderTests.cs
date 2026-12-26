using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// An extended bolus of 3 U over two hours that a pump connector reports as a bolus and AAPS as a temp basal over a
/// 1.0 U/h schedule, read half way.
/// </summary>
[Trait("Category", "Unit")]
public class ExtendedBolusOfTwoSourcesReaderTests
{
    private static readonly DateTime Start = new(2026, 3, 10, 10, 0, 0, DateTimeKind.Utc);

    private readonly TempBasal _temp = new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = Start,
        EndTimestamp = Start.AddHours(2),
        Rate = 2.5,
        Origin = TempBasalOrigin.ExtendedBolus,
        Device = "openaps://AndroidAPS",
    };

    private InsulinDeliveryReader Reader(bool bolusStored, double minutes = 120)
    {
        var temps = new Mock<ITempBasalRepository>();
        PumpDeliveryStores.HoldTempBasals(temps, _temp);
        var boluses = new Mock<IBolusRepository>();
        PumpDeliveryStores.HoldBoluses(boluses, bolusStored
            ? [new Bolus { Timestamp = Start, Insulin = 1.5 * minutes / 60, BolusType = Core.Models.V4.BolusType.Square, Duration = minutes, DataSource = "glooko-connector" }]
            : []);
        return InsulinDeliveryReaders.Over(temps.Object, boluses: boluses.Object, basalSegments: MockBasalSegments.Flat(1.0).Object);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 5)]
    public async Task TheReservoirCountsTheBasalWithoutTheInsulinOfTheBolus(bool bolusStored, double basal)
    {
        var delivered = await Reader(bolusStored).PumpDeliveredAsync(Start, Start.AddHours(2), 1000, CancellationToken.None);

        delivered.BasalUnits.Should().BeApproximately(basal, 1e-9);
        delivered.TempBasalsRead.Should().Be(1);
    }

    private CurrentBasalReader Current(bool bolusStored) => new(
        Reader(bolusStored), Mock.Of<IApsSnapshotRepository>(), new CategoryReadContext(), TimeProvider.System, NullLogger<CurrentBasalReader>.Instance);

    [Theory]
    [InlineData(true, 1.0, TempBasalOrigin.Scheduled)]
    [InlineData(false, 2.5, TempBasalOrigin.ExtendedBolus)]
    public async Task TheBasalShownNowIsTheSchedule(bool bolusStored, double rate, TempBasalOrigin origin)
    {
        var current = Current(bolusStored);

        (await current.ReadAsync(new DateTimeOffset(Start.AddHours(1)).ToUnixTimeMilliseconds(), CancellationToken.None))!.Rate
            .Should().Be(rate);
        var running = (await current.ReadRunningAsync(Start.AddHours(1), CancellationToken.None)).Piece!;
        (running.Rate, running.Origin).Should().Be((rate, origin));
    }

    /// <summary>The pump's source reports the first half hour only, so the rest of the temp basal counts.</summary>
    [Fact]
    public async Task ATempBasalThatRunsOnAfterTheBolusIsShownWithItsOwnEnd()
    {
        var current = new CurrentBasalReader(
            Reader(bolusStored: true, minutes: 30), Mock.Of<IApsSnapshotRepository>(), new CategoryReadContext(), TimeProvider.System,
            NullLogger<CurrentBasalReader>.Instance);

        var basal = (await current.ReadAsync(new DateTimeOffset(Start.AddHours(1)).ToUnixTimeMilliseconds(), CancellationToken.None))!;

        (basal.Rate, basal.EndMills).Should().Be((2.5, new DateTimeOffset(Start.AddHours(2)).ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task TheRecordToEndIsTheStoredOne() =>
        (await Current(bolusStored: true).ReadRunningRecordsAsync(Start.AddHours(1), CancellationToken.None))
            .Single().Should().BeSameAs(_temp);
}
