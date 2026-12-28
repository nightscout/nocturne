using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

public class NocturneRemoteHeartRateSleepTests
{
    private static readonly DateTime Origin = new(2026, 1, 3, 8, 0, 0, DateTimeKind.Utc);

    private static DateTime HoursAfterOrigin(int hours) => Origin.AddHours(hours);

    [Fact]
    public void TheCardListsHeartRateAndSleep_EachWithItsOwnToggle()
    {
        var supported = typeof(NocturneRemoteConnectorConfiguration)
            .GetCustomAttribute<ConnectorRegistrationAttribute>()!.SupportedDataTypes;
        supported.Should().Contain([SyncDataType.HeartRate, SyncDataType.Sleep]);

        var config = new NocturneRemoteConnectorConfiguration { SyncHeartRate = false };
        config.IsDataTypeEnabled(SyncDataType.HeartRate).Should().BeFalse();
        config.IsDataTypeEnabled(SyncDataType.Sleep).Should().BeTrue();
    }

    [Fact]
    public async Task SyncDataAsync_CopiesHeartRateFromTheRemote_EachKeepingItsRemoteId()
    {
        var remote = new RemoteFake().WithHeartRates(5);
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Contain(SyncDataType.HeartRate, 5);
        fixture.Publisher.Stored.Keys.Should().BeEquivalentTo(
            Enumerable.Range(0, 5).Select(i => (nameof(HeartRate), RemoteFake.HeartRateId(i))));
        fixture.Publisher.Stored.Values.Cast<HeartRate>().Should().OnlyContain(h => h.Bpm == 70);
    }

    [Fact]
    public async Task SyncDataAsync_ASecondHeartRateSyncOfTheSameRange_StoresNoDuplicates()
    {
        var remote = new RemoteFake().WithHeartRates(5);
        var fixture = new Fixture(remote);

        await fixture.SyncAsync(SyncDataType.HeartRate);
        await fixture.SyncAsync(SyncDataType.HeartRate, from: Origin.AddDays(-1), to: Origin.AddDays(1));

        fixture.Publisher.Offered[nameof(HeartRate)].Should().Be(10, "the second sync read the whole range again");
        fixture.Publisher.StoredCount.Should().Be(5);
    }

    [Fact]
    public async Task SyncDataAsync_AHeartRateAnActivitySyncStoredFirst_IsNotStoredAgain()
    {
        var remote = new RemoteFake().WithHeartRates(3);
        var fixture = new Fixture(remote);
        await fixture.Publisher.PublishHeartRatesAsync(
            [new HeartRate { Id = RemoteFake.HeartRateId(1), Timestamp = HoursAfterOrigin(-1), Bpm = 70 }],
            "nocturne-remote-connector", WriteOrigin.Live);

        await fixture.SyncAsync(SyncDataType.HeartRate);

        fixture.Publisher.StoredCount.Should().Be(3);
    }

    [Fact]
    public async Task SyncDataAsync_AfterAHeartRateSync_ResumesFromTheNewestReadingItReached()
    {
        var remote = new RemoteFake().WithHeartRates(6);
        var fixture = new Fixture(remote);
        await fixture.SyncAsync(SyncDataType.HeartRate);
        remote.Requests.Count(u => u.Contains("/HeartRate")).Should().Be(2, "a full crawl asks for the oldest reading, then reads the one window");

        remote.Requests.Clear();
        remote.WithHeartRates(7);
        await fixture.SyncAsync(SyncDataType.HeartRate);

        remote.Requests.Count(u => u.Contains("/HeartRate")).Should().Be(1, "the catch-up reads one window above its resume point");
        fixture.Publisher.Offered[nameof(HeartRate)].Should().Be(6 + 2, "only the newest page and the overlap were offered again");
        fixture.Publisher.StoredCount.Should().Be(7);
    }

    [Fact]
    public async Task SyncDataAsync_AHeartRateRange_ReadsEveryReadingOnItsBounds_AndNothingBeyond()
    {
        var from = HoursAfterOrigin(-5);
        var to = HoursAfterOrigin(-2);
        var remote = new RemoteFake().WithHeartRatesAt(
            to + TimeSpan.FromTicks(10), to, from, from - TimeSpan.FromTicks(10));
        var fixture = new Fixture(remote);

        await fixture.SyncAsync(SyncDataType.HeartRate, from, to);

        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo(
            new[] { 1, 2 }.Select(RemoteFake.HeartRateId));
    }

    [Fact]
    public async Task SyncDataAsync_HeartRateSharingATimeAcrossAPageEnd_IsReadOnceEach_WhateverOrderTheRemoteTiesIn()
    {
        var tie = HoursAfterOrigin(-6);
        var remote = new RemoteFake().WithHeartRatesAt(
            HoursAfterOrigin(-9), HoursAfterOrigin(-8), tie, tie, HoursAfterOrigin(-4));
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 3;

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo(
            Enumerable.Range(0, 5).Select(RemoteFake.HeartRateId));
        fixture.Publisher.Offered[nameof(HeartRate)].Should().Be(5, "the readings read twice at a page end are dropped before publishing");
    }

    [Fact]
    public async Task SyncDataAsync_MoreHeartRatesAtOneTimeThanAPage_FailsTheTypeRatherThanSkipOne()
    {
        var tie = HoursAfterOrigin(-6);
        var remote = new RemoteFake().WithHeartRatesAt(tie, tie, tie);
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 3;

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("share one time");
    }

    [Fact]
    public async Task SyncDataAsync_ARemoteWithNoHeartRate_AsksOnlyForItsOldestReading()
    {
        var remote = new RemoteFake();
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        remote.Requests.Where(u => u.Contains("/HeartRate")).Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_ACatchUpWhoseNewestRemoteReadingIsAYearOld_CostsFewRequests_AndPublishesIt()
    {
        var remote = new RemoteFake().WithHeartRatesAt(Origin.AddDays(-1));
        var fixture = new Fixture(remote);
        await fixture.SyncAsync(SyncDataType.HeartRate);
        fixture.Time.Advance(TimeSpan.FromDays(401));
        var newest = fixture.Time.GetUtcNow().UtcDateTime.AddDays(-400);
        remote.WithHeartRatesAt(Origin.AddDays(-1), newest);
        remote.Requests.Clear();

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().Contain(RemoteFake.HeartRateId(1));
        remote.Requests.Count(u => u.Contains("/HeartRate")).Should().BeLessThanOrEqualTo(12, "an empty window doubles the next one");
    }

    [Fact]
    public async Task SyncDataAsync_AResumedCrawlWithOneReadingDecadesBack_FinishesInFewRequests_AndPublishesEveryReading()
    {
        var readings = new[] { new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), Origin, Origin.AddDays(-1), Origin.AddDays(-2) };
        var remote = new RemoteFake().WithHeartRatesAt(readings);
        var fixture = new Fixture(remote);
        var budget = TimeSpan.FromSeconds(30);
        fixture.Service.BackfillBudget = budget;
        remote.OnRequest = _ =>
        {
            if (remote.Requests.Count(u => u.Contains("/HeartRate")) == 3)
                fixture.Time.Advance(budget);
        };
        await fixture.SyncAsync(SyncDataType.HeartRate);
        fixture.Publisher.StoredCount.Should().Be(2, "the budget ran out after the second window");

        remote.OnRequest = null;
        remote.Requests.Clear();
        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.StoredCount.Should().Be(4);
        remote.Requests.Count(u => u.Contains("/HeartRate")).Should().BeLessThanOrEqualTo(30, "a gap of nine thousand days is not nine thousand windows");
    }

    [Fact]
    public async Task SyncDataAsync_AWidenedHeartRateWindowWithAFullFirstPage_IsHalvedToADay_AndEveryReadingPublishedOnce()
    {
        var now = Origin.AddHours(1);
        var floor = now.AddDays(-6.5);
        var remote = new RemoteFake().WithHeartRatesAt(
            now.AddDays(-3).AddHours(-2), now.AddDays(-3).AddHours(-6),
            now.AddDays(-3).AddHours(-10), now.AddDays(-3).AddHours(-14), floor);
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 3;

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo(
            Enumerable.Range(0, 5).Select(RemoteFake.HeartRateId));
        fixture.Publisher.Offered[nameof(HeartRate)].Should().Be(5, "no reading is published twice");
        var windows = remote.Requests.Where(u => u.Contains("/HeartRate") && RemoteFake.Number(u, "count") == 3)
            .Select(RemoteFake.RangeOf).Select(r => (From: r.From!.Value, To: r.To!.Value)).ToList();
        var widened = windows.MaxBy(w => w.To - w.From).To;
        var wholeSpan = widened - floor;
        windows.Where(w => w.To == widened).Select(w => w.To - w.From).Should().Contain(
            new[] { wholeSpan, wholeSpan / 2, TimeSpan.FromDays(1) },
            "the window found after two empty ones is halved until it is a day, rather than read whole");
    }

    [Fact]
    public async Task SyncDataAsync_AHeartRateDayWithAFullFirstPage_IsReadOnPageByPage()
    {
        var now = Origin.AddHours(1);
        var remote = new RemoteFake().WithHeartRatesAt(
            now.AddHours(-1), now.AddHours(-2), now.AddHours(-3), now.AddHours(-4), now.AddDays(-4));
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 3;

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo(
            Enumerable.Range(0, 5).Select(RemoteFake.HeartRateId));
        fixture.Publisher.Offered[nameof(HeartRate)].Should().Be(5);
    }

    [Fact]
    public async Task SyncDataAsync_AHeartRateWindowOfSeveralPages_PublishesItsNewestPageFirst()
    {
        var remote = new RemoteFake().WithHeartRatesAt(
            Enumerable.Range(0, 5).Select(i => HoursAfterOrigin(i - 4)).ToArray());
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 3;
        var budget = TimeSpan.FromSeconds(30);
        fixture.Service.BackfillBudget = budget;
        remote.OnRequest = _ =>
        {
            if (remote.Requests.Count(u => u.Contains("/HeartRate")) == 3)
                fixture.Time.Advance(budget);
        };

        await fixture.SyncAsync(SyncDataType.HeartRate);

        fixture.Publisher.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo(
            new[] { 2, 3, 4 }.Select(RemoteFake.HeartRateId), "the run stopped after its first page");
    }

    [Fact]
    public async Task SyncDataAsync_ACrawlStoppedPartWay_ResumesWithoutReadingAnythingAboveTheMark()
    {
        var readings = Enumerable.Range(0, 5).Select(day => Origin.AddDays(-day)).ToArray();
        var remote = new RemoteFake().WithHeartRatesAt(readings);
        var fixture = new Fixture(remote);
        var budget = TimeSpan.FromSeconds(30);
        fixture.Service.BackfillBudget = budget;
        remote.OnRequest = _ =>
        {
            if (remote.Requests.Count(u => u.Contains("/HeartRate")) == 3)
                fixture.Time.Advance(budget);
        };

        await fixture.SyncAsync(SyncDataType.HeartRate);

        fixture.Publisher.StoredCount.Should().Be(2, "the budget ran out after the second window");
        var mark = readings[1];

        remote.OnRequest = null;
        remote.Requests.Clear();
        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        fixture.Publisher.StoredCount.Should().Be(5);
        var asked = remote.Requests.Where(u => u.Contains("/HeartRate")).Select(RemoteFake.RangeOf).ToList();
        asked.Should().OnlyContain(r => r.From != null && r.To != null && r.Skip == 0, "no read walks the list from its newest end");
        asked.Where(r => r.From < mark).Should().OnlyContain(
            r => r.To <= mark + TimeSpan.FromTicks(10), "the deep crawl never reads above the mark");
        asked.Where(r => r.From >= mark).Should().ContainSingle("the catch-up reads the newest window once");
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheHeartRateEndpointRefusesTheScope_LeavesTheTypeOutOfAGoodSync()
    {
        var remote = new RemoteFake().WithHeartRates(2);
        remote.HeartRateStatus = HttpStatusCode.Forbidden;
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.HeartRate);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.TypesNotPermitted.Should().Equal(SyncDataType.HeartRate);
        result.ItemsSynced.Should().NotContainKey(SyncDataType.HeartRate);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheSleepEndpointRefusesTheScope_LeavesTheTypeOutOfAGoodSync()
    {
        var remote = new RemoteFake().WithSleep(2);
        remote.SleepStatus = HttpStatusCode.Forbidden;
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.Sleep);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.TypesNotPermitted.Should().Equal(SyncDataType.Sleep);
        result.ItemsSynced.Should().NotContainKey(SyncDataType.Sleep);
    }

    [Fact]
    public async Task SyncDataAsync_AFirstSleepCrawlOfManySessions_PublishesAPageBeforeReadingTheNext()
    {
        var remote = new RemoteFake().WithSleep(60);
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 500;
        var storedAsEachListPageWasAsked = new List<int>();
        remote.OnRequest = uri =>
        {
            if (uri.AbsolutePath == NocturneRemoteConstants.SleepSessions)
                storedAsEachListPageWasAsked.Add(fixture.Publisher.StoredCount);
        };

        var result = await fixture.SyncAsync(SyncDataType.Sleep);

        result.Success.Should().BeTrue();
        fixture.Publisher.StoredCount.Should().Be(60);
        var limits = remote.Requests.Where(u => u.Contains("/sleep/sessions?")).Select(u => RemoteFake.Number(u, "limit")).ToList();
        limits.Should().HaveCountGreaterThan(1).And.OnlyContain(limit => limit <= 50);
        storedAsEachListPageWasAsked.Should().Equal(
            Enumerable.Range(0, storedAsEachListPageWasAsked.Count).Select(i => limits[0] * i),
            "each page of sessions is published before the next page is listed");
    }

    [Fact]
    public async Task SyncDataAsync_CopiesSleepSessionsWithTheirStagesAndSamples_KeyedLikeAnActivitySleep()
    {
        var remote = new RemoteFake().WithSleep(3);
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.Sleep);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Contain(SyncDataType.Sleep, 3);
        var stored = fixture.Publisher.Stored.Values.Cast<SleepSession>().OrderBy(s => s.StartTime).ToList();
        stored.Should().HaveCount(3);
        stored.Should().OnlyContain(s => s.Stages!.Count == 1 && s.BiometricSamples!.Count == 1);
        stored.Select(s => s.OriginalId).Should().Equal(Enumerable.Range(0, 3).Select(RemoteFake.SleepId));
        stored.Should().OnlyContain(s => s.Id == null && s.Source == ActivityRouting.SleepSessionSource);
        remote.Requests.Count(u => u.Contains("/sleep/sessions/")).Should().Be(3, "each session is read by id for its stages");
    }

    [Fact]
    public async Task SyncDataAsync_ASleepStageOutsideItsSessionOrEndingBeforeItStarts_IsCopiedAsTheRemoteHoldsIt()
    {
        var remote = new RemoteFake { StageMinutes = [(-10, 30), (60, 30), (470, 500)] }.WithSleep(2);
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.Sleep);

        result.Success.Should().BeTrue();
        var stored = fixture.Publisher.Stored.Values.Cast<SleepSession>().ToList();
        stored.Should().HaveCount(2);
        foreach (var session in stored)
            session.Stages!.Select(s => ((s.StartTime - session.StartTime).TotalMinutes, (s.EndTime - session.StartTime).TotalMinutes))
                .Should().Equal((-10d, 30d), (60d, 30d), (470d, 500d));
    }

    [Fact]
    public async Task SyncDataAsync_ASecondSleepSyncOfTheSameRange_StoresNoDuplicates()
    {
        var remote = new RemoteFake().WithSleep(3);
        var fixture = new Fixture(remote);

        await fixture.SyncAsync(SyncDataType.Sleep);
        await fixture.SyncAsync(SyncDataType.Sleep, from: Origin.AddDays(-12), to: Origin.AddDays(1));

        fixture.Publisher.Offered[nameof(SleepSession)].Should().Be(6, "the second sync read the whole range again");
        fixture.Publisher.StoredCount.Should().Be(3);
    }

    [Fact]
    public async Task SyncDataAsync_ASleepSessionAnActivitySyncStoredFirst_IsNotStoredAgain()
    {
        var remote = new RemoteFake().WithSleep(2);
        var fixture = new Fixture(remote);
        var fromActivity = new SleepSession { StartTime = Origin.AddDays(-1) };
        ActivityRouting.KeySleepSession(fromActivity, RemoteFake.SleepId(0));
        await fixture.Publisher.PublishSleepSessionsAsync([fromActivity], "nocturne-remote-connector");

        await fixture.SyncAsync(SyncDataType.Sleep);

        fixture.Publisher.StoredCount.Should().Be(2);
    }

    [Fact]
    public async Task SyncDataAsync_AfterASleepSync_AsksOnlyForSessionsFromWhereItReached()
    {
        var remote = new RemoteFake().WithSleep(3);
        var fixture = new Fixture(remote);
        await fixture.SyncAsync(SyncDataType.Sleep);
        remote.Requests.First(u => u.Contains("/sleep/sessions?")).Should().NotContain("from=");

        remote.Requests.Clear();
        await fixture.SyncAsync(SyncDataType.Sleep);

        remote.Requests.First(u => u.Contains("/sleep/sessions?")).Should()
            .Contain($"from={RemoteFake.SleepStart(2).AddMinutes(-5).ToString("o", CultureInfo.InvariantCulture)}");
    }

    [Fact]
    public async Task SyncDataAsync_ASleepCatchUpThatPublishedAFullPage_OwesItsRangeBeforeReadingTheNextPage()
    {
        var remote = new RemoteFake().WithSleep(10);
        var fixture = new Fixture(remote);
        fixture.Config.MaxCount = 500;
        await fixture.SyncAsync(SyncDataType.Sleep);
        remote.WithSleep(60);
        var state = (InMemoryConnectorStateStore)fixture.Publisher.State;
        var owedWhenEachListPageWasAsked = new List<bool>();
        remote.OnRequest = uri =>
        {
            if (uri.AbsolutePath == NocturneRemoteConstants.SleepSessions)
                owedWhenEachListPageWasAsked.Add(state.Resume.ContainsKey("Sleep.GapFrom"));
        };

        await fixture.SyncAsync(SyncDataType.Sleep);

        owedWhenEachListPageWasAsked.Should().Equal(
            [false, true, true], "a page of the size the list is asked for is a full page");
    }

    [Fact]
    public async Task SyncDataAsync_WithHeartRateAndSleepActive_ReadsThemFromTheirOwnEndpointsAndNotFromActivity()
    {
        var remote = new RemoteFake().WithHeartRates(1).WithSleep(1).WithActivities();
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.Activity, SyncDataType.HeartRate, SyncDataType.Sleep);

        fixture.Publisher.Offered[nameof(Activity)].Should().Be(1, "only the walk is left to the activity write");
        result.ItemsSynced.Should().Contain(SyncDataType.Activity, 1);
        result.ItemsSynced.Should().Contain(SyncDataType.HeartRate, 1).And.Contain(SyncDataType.Sleep, 1);
    }

    [Fact]
    public async Task SyncDataAsync_WithHeartRateAndSleepNotActive_LeavesThemToTheActivityWrite()
    {
        var remote = new RemoteFake().WithHeartRates(1).WithSleep(1).WithActivities();
        var fixture = new Fixture(remote);

        var result = await fixture.SyncAsync(SyncDataType.Activity);

        fixture.Publisher.Offered[nameof(Activity)].Should().Be(3);
        result.ItemsSynced.Should().Contain(SyncDataType.Activity, 3);
        remote.Requests.Should().NotContain(u => u.Contains("/HeartRate") || u.Contains("/sleep/sessions"));
    }

    private sealed class Fixture
    {
        internal StoringConnectorPublisher Publisher { get; } = new();
        internal NocturneRemoteConnectorConfiguration Config { get; } = new()
        {
            Url = "https://remote.example",
            AccessToken = "direct-grant-token",
            MaxCount = 50,
            MaxRetryAttempts = 1,
        };

        internal FakeTimeProvider Time { get; } = new(new DateTimeOffset(Origin.AddHours(1)));

        internal NocturneRemoteConnectorService Service { get; }

        internal Fixture(RemoteFake remote)
        {
            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.Copied).Returns(new NothingCopied());
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Publisher.Glucose);
            publisher.Setup(p => p.Treatments).Returns(Publisher.Treatments);
            publisher.Setup(p => p.Device).Returns(Publisher.Device);
            publisher.Setup(p => p.Metadata).Returns(Publisher.Metadata);
            publisher.Setup(p => p.State).Returns(Publisher.State);

            Service = new NocturneRemoteConnectorService(
                new HttpClient(remote),
                Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
                NullLogger<NocturneRemoteConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                new RecordLookups(),
                Mock.Of<ITenantAccessor>(),
                Time,
                publisher.Object);
        }

        internal Task<SyncResult> SyncAsync(params SyncDataType[] types) =>
            Service.SyncDataAsync(new SyncRequest { DataTypes = [.. types] }, Config, CancellationToken.None);

        internal Task<SyncResult> SyncAsync(SyncDataType type, DateTime from, DateTime to) =>
            Service.SyncDataAsync(
                new SyncRequest { From = from, To = to, DataTypes = [type] }, Config, CancellationToken.None);
    }

    private sealed class RemoteFake : HttpMessageHandler
    {
        private readonly List<(string Id, DateTime At)> _heartRates = [];
        private readonly List<(string Id, DateTime Start)> _sleep = [];
        private bool _activities;

        internal List<string> Requests { get; } = [];

        internal Action<Uri>? OnRequest { get; set; }

        internal HttpStatusCode? HeartRateStatus { get; set; }

        internal HttpStatusCode? SleepStatus { get; set; }

        /// <summary>The stages of every session, in minutes from its start.</summary>
        internal (int From, int To)[] StageMinutes { get; init; } = [(0, 480)];

        internal static string HeartRateId(int index) => $"hr-{index}";

        internal static string SleepId(int index) => $"0199aaaa-bbbb-7ccc-8ddd-{index:D12}";

        internal static DateTime SleepStart(int index) => Origin.AddDays(index - 10);

        internal RemoteFake WithHeartRates(int count)
        {
            _heartRates.Clear();
            _heartRates.AddRange(Enumerable.Range(0, count).Select(i => (HeartRateId(i), HoursAfterOrigin(i - 10))));
            return this;
        }

        internal RemoteFake WithHeartRatesAt(params DateTime[] times)
        {
            _heartRates.Clear();
            _heartRates.AddRange(times.Select((at, i) => (HeartRateId(i), at)));
            return this;
        }

        internal RemoteFake WithSleep(int count)
        {
            _sleep.Clear();
            _sleep.AddRange(Enumerable.Range(0, count).Select(i => (SleepId(i), SleepStart(i))));
            return this;
        }

        internal RemoteFake WithActivities()
        {
            _activities = true;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri.ToString());
            OnRequest?.Invoke(uri);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var path = uri.AbsolutePath;

            HttpResponseMessage response;
            if (path.EndsWith("/all-sources", StringComparison.Ordinal))
            {
                // A remote from before the lists of every source, which NocturneRemoteFollowsRowDeletesTests covers.
                Requests.RemoveAt(Requests.Count - 1);
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            else if (path == NocturneRemoteConstants.HeartRate)
                response = HeartRateStatus is { } status ? Refusal(status, "heartrate.read") : HeartRatePage(query);
            else if (path == NocturneRemoteConstants.SleepSessions)
                response = SleepStatus is { } refused ? Refusal(refused, "sleep.read") : SleepPage(query);
            else if (path.StartsWith(NocturneRemoteConstants.SleepSessions + "/", StringComparison.Ordinal))
                response = SleepDetail(path[(NocturneRemoteConstants.SleepSessions.Length + 1)..]);
            else if (path == NocturneRemoteConstants.Activity)
                response = ActivityPage();
            else
                response = Paged([], 0, 0);

            return Task.FromResult(response);
        }

        private HttpResponseMessage HeartRatePage(System.Collections.Specialized.NameValueCollection query)
        {
            if (query["from"] is not { } from || query["to"] is not { } to)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);

            var lower = ParseTime(from);
            var upper = ParseTime(to);
            var flip = Requests.Count(u => u.Contains("/HeartRate")) % 2 == 1;
            var inRange = _heartRates.Where(h => h.At >= lower && h.At < upper).OrderBy(h => h.At);
            var page = (flip ? inRange.ThenByDescending(h => h.Id) : inRange.ThenBy(h => h.Id))
                .Skip(int.Parse(query["skip"]!))
                .Take(int.Parse(query["count"]!));
            return Json("[" + string.Join(",", page.Select(h =>
                $$"""{"_id":"{{h.Id}}","timestamp":"{{Iso(h.At)}}","bpm":70,"accuracy":1}""")) + "]");
        }

        internal static (DateTime? From, DateTime? To, int Skip) RangeOf(string url) =>
            (TimeOf(url, "from"), TimeOf(url, "to"), Number(url, "skip"));

        internal static int Number(string url, string name) =>
            int.Parse(HttpUtility.ParseQueryString(new Uri(url).Query)[name]!);

        private static DateTime? TimeOf(string url, string name) =>
            HttpUtility.ParseQueryString(new Uri(url).Query)[name] is { } value ? ParseTime(value) : null;

        private static DateTime ParseTime(string value) =>
            DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        private static HttpResponseMessage Refusal(HttpStatusCode status, string scope) =>
            new(status)
            {
                Content = new StringContent(
                    $$"""{"title":"Forbidden","detail":"This operation requires the '{{scope}}' scope."}""",
                    Encoding.UTF8, "application/json"),
            };

        private HttpResponseMessage SleepPage(System.Collections.Specialized.NameValueCollection query)
        {
            var from = query["from"] is { } f ? DateTime.Parse(f, null, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal) : (DateTime?)null;
            var inRange = _sleep.Where(s => from is null || s.Start >= from).OrderByDescending(s => s.Start).ToList();
            var offset = int.Parse(query["offset"]!);
            var limit = int.Parse(query["limit"]!);
            return Paged(inRange.Skip(offset).Take(limit).Select(s => SessionJson(s.Id, s.Start, detail: false)), offset, inRange.Count, limit);
        }

        private HttpResponseMessage SleepDetail(string id)
        {
            var found = _sleep.Single(s => s.Id == id);
            return Json(SessionJson(found.Id, found.Start, detail: true));
        }

        private HttpResponseMessage ActivityPage()
        {
            if (!_activities)
                return Paged([], 0, 0);

            var at = new DateTimeOffset(Origin).ToUnixTimeMilliseconds();
            return Paged(
            [
                $$"""{"_id":"walk-1","mills":{{at}},"type":"Walking"}""",
                $$"""{"_id":"{{HeartRateId(0)}}","mills":{{at}},"type":"hr-bpm","bpm":70,"accuracy":1}""",
                $$"""{"_id":"{{SleepId(0)}}","mills":{{at}},"type":"sleep","duration":480}""",
            ], 0, 3);
        }

        private string SessionJson(string id, DateTime start, bool detail)
        {
            var end = start.AddHours(8);
            var stages = string.Join(",", StageMinutes.Select((s, i) =>
                $$"""{"startTime":"{{Iso(start.AddMinutes(s.From))}}","endTime":"{{Iso(start.AddMinutes(s.To))}}","ordinal":{{i}}}"""));
            var children = detail
                ? $$""","stages":[{{stages}}],"biometricSamples":[{"timestamp":"{{Iso(start)}}","heartRate":55}]"""
                : string.Empty;
            return $$"""{"id":"{{id}}","startTime":"{{Iso(start)}}","endTime":"{{Iso(end)}}","durationMs":28800000,"totalSleepMs":28800000{{children}}}""";
        }

        private static HttpResponseMessage Paged(IEnumerable<string> records, int offset, int total, int limit = 50) =>
            Json("{\"data\":[" + string.Join(",", records)
                 + "],\"pagination\":{\"limit\":" + limit + ",\"offset\":" + offset + ",\"total\":" + total + "}}");

        private static string Iso(DateTime at) => at.ToString("o", CultureInfo.InvariantCulture);

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
