using Nocturne.API.Services.Devices;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Devices;

[Trait("Category", "Unit")]
public class LastPumpLevelsTests
{
    private const string CareLink = "CareLink BLE";
    private static readonly DateTime Now = new(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc);

    private static PumpSnapshot At(int minutesAgo, double? units, int? percent, string? device = CareLink, string? source = null) => new()
    {
        Timestamp = Now.AddMinutes(-minutesAgo),
        Reservoir = units,
        BatteryPercent = percent,
        Device = device,
        DataSource = source,
    };

    /// <summary>The levels a read of the store and a read among snapshots already read give, which must be the same.</summary>
    private static async Task<LastPumpLevels> LevelsAsync(params PumpSnapshot[] oldestFirst)
    {
        var pumps = new Mock<IPumpSnapshotRepository>();
        pumps.Setup(p => p.GetLatestAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(oldestFirst[^1]);
        pumps.Setup(p => p.GetLastWithLevelAsync(It.IsAny<PumpSnapshot>(), It.IsAny<PumpLevel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PumpSnapshot of, PumpLevel level, CancellationToken _) =>
                oldestFirst.LastOrDefault(s => CareLinkLevels.MayStandFor(s, of, level)));

        var read = (await LastPumpLevels.ReadAsync(pumps.Object, null, CancellationToken.None))!;
        LastPumpLevels.Among(oldestFirst, oldestFirst[^1]).Should().Be(read);
        return read;
    }

    private static long Mills(int minutesAgo) => new DateTimeOffset(Now.AddMinutes(-minutesAgo)).ToUnixTimeMilliseconds();

    [Fact]
    public async Task ALevelThatIsLeftOut_IsTheLastOne_WithItsOwnTime()
    {
        var levels = await LevelsAsync(At(60, 80, 70), At(30, 12, null), At(5, null, 55), At(0, null, null));

        (levels.Reservoir, levels.ReservoirMills).Should().Be((12, Mills(30)));
        (levels.BatteryPercent, levels.BatteryMills).Should().Be((55, Mills(5)));
        levels.Newest.Timestamp.Should().Be(Now);
    }

    [Fact]
    public async Task AZeroStoredBeforeTheRule_IsNoLevel()
    {
        var levels = await LevelsAsync(At(30, 12, 15), At(5, 0, 0), At(0, null, null));

        (levels.Reservoir, levels.BatteryPercent).Should().Be((12, 15));
    }

    [Fact]
    public async Task AReservoirAPersonTypedIn_StandsForANewerGap()
    {
        var levels = await LevelsAsync(At(60, 12, 80), At(30, 200, null, device: null, source: DataSources.ManualEntry), At(0, null, null));

        (levels.Reservoir, levels.BatteryPercent).Should().Be((200, 80));
    }

    /// <summary>A pod above 50 U reports no level, and the last one was of the pod before it.</summary>
    [Theory]
    [InlineData("loop://phone")]
    [InlineData("openaps://phone")]
    [InlineData(null)]
    public async Task AnotherPumpWithoutALevel_HasNone(string? device)
    {
        var levels = await LevelsAsync(At(30, 3, 15, device), At(0, null, null, device));

        (levels.Reservoir, levels.ReservoirMills).Should().Be((null, null));
        (levels.BatteryPercent, levels.BatteryMills).Should().Be((null, null));
    }

    [Fact]
    public async Task AZeroOfAnotherPump_StaysALevel() =>
        (await LevelsAsync(At(0, 0, 0, "loop://phone"))).Should().Match<LastPumpLevels>(l => l.Reservoir == 0 && l.BatteryPercent == 0);

    /// <summary>A person who reports an empty reservoir under the name of the pump means it.</summary>
    [Fact]
    public async Task AZeroAPersonTypedIn_IsALevel() =>
        (await LevelsAsync(At(60, 12, 80), At(30, 0, null, source: DataSources.ManualEntry), At(0, null, null))).Reservoir.Should().Be(0);

    [Theory]
    [InlineData(14 * 24 * 60, 9)]
    [InlineData(14 * 24 * 60 + 1, null)]
    public async Task ALevelPastTheReach_StandsForNothing(int minutesAgo, int? expected) =>
        (await LevelsAsync(At(minutesAgo, 9, 9), At(0, null, null))).BatteryPercent.Should().Be(expected);

    [Fact]
    public async Task TwoPumpsOfOneFamily_AreApart()
    {
        var other = At(5, 100, 90);
        other.DeviceId = Guid.NewGuid();

        (await LevelsAsync(At(30, 12, 15), other, At(0, null, null))).Reservoir.Should().Be(12);
    }
}
