using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Entries;

[Trait("Category", "Unit")]
public class SignalREntryEventSinkTests
{
    private readonly Mock<ITenantCache> _cache = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly SignalREntryEventSink _sut;
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    public SignalREntryEventSinkTests()
    {
        _sut = new SignalREntryEventSink(_cache.Object, _broadcast.Object, _time, NullLogger<SignalREntryEventSink>.Instance);
    }

    private List<StorageDocumentEvent> Sent(string method) =>
        _broadcast.Invocations
            .Where(i => i.Method.Name == method)
            .Select(i => (StorageDocumentEvent)i.Arguments[1]!)
            .ToList();

    private List<Entry[]> DataUpdates() =>
        _broadcast.Invocations
            .Where(i => i.Method.Name == nameof(ISignalRBroadcastService.BroadcastDataUpdateAsync))
            .Select(i => (Entry[])i.Arguments[0]!)
            .ToList();

    [Fact]
    public async Task OnCreatedAsync_ReadingHoursAheadBesideACurrentOne_LeavesOnlyTheCurrentOneInDataUpdate()
    {
        var current = Reading("sgv", Now);
        var ahead = Reading("sgv", Now.AddHours(3));

        await _sut.OnCreatedAsync([current, ahead]);

        DataUpdates().Should().ContainSingle().Which.Should().Equal(current);
    }

    [Fact]
    public async Task OnCreatedAsync_ReadingHoursAhead_StaysInItsStorageEventFlaggedAndTheCurrentOneIsNot()
    {
        var current = Reading("sgv", Now);
        var ahead = Reading("sgv", Now.AddHours(3));

        await _sut.OnCreatedAsync([current, ahead]);

        Sent(nameof(ISignalRBroadcastService.BroadcastStorageCreateAsync))
            .Select(e => (e.Doc, e.BeyondClockSkew))
            .Should().Equal((current, false), (ahead, true));
    }

    [Fact]
    public async Task OnCreatedAsync_ReadingJustInsideTheBound_IsPushedToTheWebApp()
    {
        var edge = Reading("sgv", Now.AddMinutes(4));

        await _sut.OnCreatedAsync([edge]);

        DataUpdates().Should().ContainSingle().Which.Should().Equal(edge);
        Sent(nameof(ISignalRBroadcastService.BroadcastStorageCreateAsync)).Should().ContainSingle()
            .Which.BeyondClockSkew.Should().BeFalse();
    }

    [Fact]
    public async Task OnCreatedAsync_ReadingJustPastTheBound_IsHeldBack()
    {
        var late = Reading("sgv", Now.AddMinutes(5).AddSeconds(1));

        await _sut.OnCreatedAsync([late]);

        DataUpdates().Should().BeEmpty();
        Sent(nameof(ISignalRBroadcastService.BroadcastStorageCreateAsync)).Should().ContainSingle()
            .Which.BeyondClockSkew.Should().BeTrue();
    }

    [Fact]
    public async Task OnCreatedAsync_ReadingAtTheBound_IsPushedToTheWebApp()
    {
        var atBound = Reading("sgv", DeviceClockSkew.LatestCredible(Now));

        await _sut.OnCreatedAsync([atBound]);

        DataUpdates().Should().ContainSingle();
        Sent(nameof(ISignalRBroadcastService.BroadcastStorageCreateAsync)).Should().ContainSingle()
            .Which.BeyondClockSkew.Should().BeFalse();
    }

    [Fact]
    public async Task OnCreatedAsync_ReadingOlderThanTheHistoryClamp_IsSentOnlyInItsStorageEvent()
    {
        var atEdge = Reading("sgv", Now.AddHours(-24));
        var older = Reading("sgv", Now.AddHours(-24).AddSeconds(-1));

        await _sut.OnCreatedAsync([atEdge, older]);

        DataUpdates().Should().ContainSingle().Which.Should().Equal(atEdge);
        Sent(nameof(ISignalRBroadcastService.BroadcastStorageCreateAsync))
            .Select(e => e.Doc).Should().Equal(atEdge, older);
    }

    [Fact]
    public async Task OnCreatedAsync_TheBoundFollowsTheClock()
    {
        var reading = Reading("sgv", Now.AddHours(3));
        _time.Advance(TimeSpan.FromHours(3));

        await _sut.OnCreatedAsync([reading]);

        DataUpdates().Should().ContainSingle();
    }

    [Theory]
    [InlineData(3 * 60, true)]
    [InlineData(4, false)]
    public async Task OnUpdatedAsync_FlagsOnlyAReadingPastTheBound(int minutesAhead, bool flagged)
    {
        await _sut.OnUpdatedAsync(Reading("sgv", Now.AddMinutes(minutesAhead)));

        Sent(nameof(ISignalRBroadcastService.BroadcastStorageUpdateAsync)).Should().ContainSingle()
            .Which.BeyondClockSkew.Should().Be(flagged);
    }

    private static Entry Reading(string type, DateTime utc) => new()
    {
        Type = type,
        Mills = new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
    };

    private List<string> ClearedFamilies() =>
        _cache.Invocations
            .Where(i => i.Method.Name == nameof(ITenantCache.RemoveFamilyAsync))
            .Select(i => (string)i.Arguments[0]!)
            .ToList();

    [Fact]
    public async Task OnWrittenAsync_BackfillIntoACompletedYear_ClearsOnlyThatYear()
    {
        await _sut.OnWrittenAsync([Reading("sgv", new DateTime(2023, 6, 15, 12, 0, 0, DateTimeKind.Utc))]);

        ClearedFamilies().Should().BeEquivalentTo(["ehba1c:2023"]);
    }

    [Fact]
    public async Task OnWrittenAsync_ReadingNearYearEnd_ClearsTheYearItsWindowReaches()
    {
        await _sut.OnWrittenAsync([Reading("mbg", new DateTime(2023, 12, 20, 12, 0, 0, DateTimeKind.Utc))]);

        ClearedFamilies().Should().BeEquivalentTo(["ehba1c:2023", "ehba1c:2024"]);
    }

    [Fact]
    public async Task OnWrittenAsync_ReadingsInTwoYears_ClearsBothAndNoOthers()
    {
        await _sut.OnWrittenAsync(
        [
            Reading("sgv", new DateTime(2021, 6, 15, 12, 0, 0, DateTimeKind.Utc)),
            Reading("sgv", new DateTime(2023, 6, 15, 12, 0, 0, DateTimeKind.Utc)),
        ]);

        ClearedFamilies().Should().BeEquivalentTo(["ehba1c:2021", "ehba1c:2023"]);
    }

    [Fact]
    public async Task OnWrittenAsync_Calibration_ClearsNothing()
    {
        await _sut.OnWrittenAsync([Reading("cal", new DateTime(2023, 6, 15, 12, 0, 0, DateTimeKind.Utc))]);

        ClearedFamilies().Should().BeEmpty();
    }

    [Fact]
    public async Task OnBulkDeletedAsync_CacheFailure_StillTellsClients()
    {
        _cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache down"));

        await _sut.OnBulkDeletedAsync(5);

        _broadcast.Verify(b => b.BroadcastStorageDeleteAsync(
            "entries", It.Is<StorageBulkDeleteEvent>(e => e.DeletedCount == 5)), Times.Once);
    }

    [Fact]
    public async Task OnBulkDeletedAsync_ClearsEveryEHbA1cYear()
    {
        await _sut.OnBulkDeletedAsync(5);

        ClearedFamilies().Should().Contain(TenantCacheFamily.EHbA1c);
    }
}
