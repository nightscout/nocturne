using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Dexcom.Configurations;
using Nocturne.Connectors.Dexcom.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Dexcom.Tests.Services;

public class DexcomConnectorServiceSyncTests
{
    private const string GlucosePath = "ReadPublisherLatestGlucoseValues";

    /// <summary>
    /// A null in Share's array is one malformed record. The service reads every entry before the
    /// mapper does, so the null has to be dropped there or the run fails on every cycle.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_NullEntryInTheShareArray_PublishesItsSiblings()
    {
        var publisher = new Mock<IConnectorPublisher>();
        var glucose = new Mock<IGlucosePublisher>();
        IReadOnlyList<SensorGlucose>? published = null;
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published = records.ToList())
            .ReturnsAsync(true);

        var service = Service(
            (_, _) => Task.FromResult(Json(
                """[null,{"WT":"Date(1781956800000)","ST":"Date(1781956800000)","DT":"Date(1781956800000+0000)","Value":120,"Trend":"Flat"}]""")),
            publisher.Object);

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        published.Should().ContainSingle().Which.Mgdl.Should().Be(120);
    }

    /// <summary>
    /// A caller who cancels has to stop the request in flight, not wait out Share's answer and then
    /// see the run reported as failed.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CallerCancelsDuringTheFetch_AbortsTheRequest()
    {
        using var caller = new CancellationTokenSource();
        var requestAborted = false;
        var service = Service(async (_, requestToken) =>
        {
            await caller.CancelAsync();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), requestToken);
            }
            catch (OperationCanceledException)
            {
                requestAborted = true;
                throw;
            }

            return Json("[]");
        });

        await FluentActions.Awaiting(() => service.SyncDataAsync(Request(), Config(), caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        requestAborted.Should().BeTrue("the caller's token has to reach the Share request");
    }

    private static HttpResponseMessage ServerError(string body) => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static string SessionOf(HttpRequestMessage request) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)["sessionID"]!;

    /// <summary>
    /// Dexcom Share can end a session hours before the expiry Nocturne caches it under, and says so with a
    /// 500. The run signs in again and reads with the new session.
    /// </summary>
    [Theory]
    [InlineData("SessionNotValid")]
    [InlineData("SessionIdNotFound")]
    public async Task SyncDataAsync_ShareEndedTheSession_SignsInAgainAndReadsWithTheNewSession(string code)
    {
        var sessions = new List<string>();
        var signIns = new SignIns();
        var service = Service((request, _) =>
        {
            sessions.Add(SessionOf(request));
            return Task.FromResult(sessions.Count == 1
                ? ServerError($$"""{"Code":"{{code}}","Message":"ended"}""")
                : Json("[]"));
        }, signIns: signIns);

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        sessions.Should().Equal("session-1", "session-2");
        signIns.Count.Should().Be(2);

        await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        sessions.Should().Equal("session-1", "session-2", "session-2");
        signIns.Count.Should().Be(2, "the new session is held for the next run");
    }

    [Fact]
    public async Task SyncDataAsync_ShareRefusesTheNewSessionToo_EndsTheRunAfterOneNewSignIn()
    {
        var reads = 0;
        var signIns = new SignIns();
        var service = Service((_, _) =>
        {
            reads++;
            return Task.FromResult(ServerError("""{"Code":"SessionNotValid"}"""));
        }, signIns: signIns);

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable, "a session refused as soon as it was issued is a fault of Dexcom's");
        result.ItemsSynced.Should().BeEmpty();
        reads.Should().Be(2);
        signIns.Count.Should().Be(2);
    }

    [Fact]
    public async Task SyncDataAsync_ShareEndedTheSessionAndRefusesTheSignIn_FailsWithTheSignInsReason()
    {
        var service = Service(
            (_, _) => Task.FromResult(ServerError("""{"Code":"SessionNotValid"}""")),
            signIns: new SignIns { Accepted = 1 });

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountLocked);
        result.ItemsSynced.Should().BeEmpty("the source was not read");
    }

    /// <summary>A 500 that names no ended session is a fault of the server, so the held session is asked again.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<html>Internal Server Error</html>")]
    [InlineData("""{"Code":"InternalError"}""")]
    public async Task SyncDataAsync_AServerFaultThatNamesNoSession_IsRetriedOnTheSameSession(string body)
    {
        var sessions = new List<string>();
        var signIns = new SignIns();
        var service = Service((request, _) =>
        {
            sessions.Add(SessionOf(request));
            return Task.FromResult(ServerError(body));
        }, signIns: signIns);

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        sessions.Should().Equal("session-1", "session-1", "session-1");
        signIns.Count.Should().Be(1);
    }

    /// <summary>
    /// A lower bound is asked of Share as the gap to the service's clock, rounded up to a whole
    /// five-minute reading.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_AsksShareForTheWindowSinceTheLowerBound()
    {
        var query = await QueryAsync(new SyncRequest
        {
            DataTypes = [SyncDataType.Glucose],
            From = Instant.UtcDateTime.AddMinutes(-32),
        }, StoredUpTo(Instant.UtcDateTime.AddMinutes(-10)));

        query.Should().Contain("minutes=35").And.Contain("maxCount=7");
    }

    /// <summary>
    /// An open request is the scheduled catch-up: it asks Share from the newest stored reading less
    /// the overlap, not from a fixed window.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_AnOpenRequest_AsksShareFromTheResumePoint()
    {
        var query = await QueryAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, StoredUpTo(Instant.UtcDateTime.AddMinutes(-30)));

        query.Should().Contain("minutes=35").And.Contain("maxCount=7");
    }

    /// <summary>
    /// A sync a person starts later than the newest stored reading also asks for what lies between, which no
    /// scheduled sync would ask for once the newer readings are stored. An earlier start is taken as given.
    /// </summary>
    [Theory]
    [InlineData(-32, true, 185)]
    [InlineData(-32, false, 185)]
    [InlineData(-240, true, 240)]
    public async Task SyncDataAsync_ASyncFromAGivenTime_LeavesNoGapAboveTheNewestStoredReading(
        int fromMinutes, bool withEnd, int asked)
    {
        var query = HttpUtility.ParseQueryString(await QueryAsync(new SyncRequest
        {
            DataTypes = [SyncDataType.Glucose],
            From = Instant.UtcDateTime.AddMinutes(fromMinutes),
            To = withEnd ? Instant.UtcDateTime : null,
        }, StoredUpTo(Instant.UtcDateTime.AddMinutes(-180))));

        int.Parse(query["minutes"]!).Should().Be(asked);
    }

    /// <summary>Share serves the last day of readings, so a first scheduled sync never asks for more.</summary>
    [Fact]
    public async Task SyncDataAsync_AnOpenRequestWithNothingStored_AsksShareForNoMoreThanOneDay()
    {
        var query = HttpUtility.ParseQueryString(
            await QueryAsync(new SyncRequest { DataTypes = [SyncDataType.Glucose] }, StoredUpTo(null)));

        int.Parse(query["minutes"]!).Should().Be(24 * 60);
        int.Parse(query["maxCount"]!).Should().Be(24 * 60 / 5);
    }

    private static IConnectorPublisher StoredUpTo(DateTime? newest)
    {
        var glucose = new Mock<IGlucosePublisher>();
        glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newest);
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore
        {
            Resume = { [DexcomConstants.LookBackStamp] = Instant.UtcDateTime },
        });
        return publisher.Object;
    }

    private static async Task<string> QueryAsync(SyncRequest syncRequest, IConnectorPublisher? publisher = null)
    {
        string? query = null;
        var service = Service((request, _) =>
        {
            query = request.RequestUri!.Query;
            return Task.FromResult(Json("[]"));
        }, publisher, new FakeTimeProvider(Instant));

        await service.SyncDataAsync(syncRequest, Config(), CancellationToken.None);

        return query!;
    }

    /// <summary>The beginning of Share is the last day of readings.</summary>
    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_AsksShareFromOneDayBeforeTheClock(string shape)
    {
        var clock = new FakeTimeProvider(Instant);
        string? query = null;
        var service = Service((request, _) =>
        {
            query = request.RequestUri!.Query;
            return Task.FromResult(Json("[]"));
        }, clock: clock);

        await service.SyncDataAsync(
            NoLowerBound.Request(shape, Instant.UtcDateTime, [SyncDataType.Glucose]), Config(), CancellationToken.None);

        var minutes = int.Parse(HttpUtility.ParseQueryString(query!)["minutes"]!);
        Instant.UtcDateTime.AddMinutes(-minutes).Should().BeCloseTo(
            Instant.UtcDateTime.AddDays(-1), TimeSpan.FromMinutes(5), "the window is rounded to whole readings");
    }

    /// <summary>A batch is stamped with the service's clock, once, whatever time its entries carry.</summary>
    [Fact]
    public async Task SyncDataAsync_StampsTheBatchWithTheServiceClock()
    {
        var clock = new FakeTimeProvider(Instant);
        var publisher = new Mock<IConnectorPublisher>();
        var glucose = new Mock<IGlucosePublisher>();
        IReadOnlyList<SensorGlucose>? published = null;
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published = records.ToList())
            .ReturnsAsync(true);
        var service = Service(
            (_, _) => Task.FromResult(Json(
                """[{"WT":"Date(1781956800000)","ST":"Date(1781956800000)","DT":"Date(1781956800000+0000)","Value":120,"Trend":"Flat"},{"WT":"Date(1781957100000)","ST":"Date(1781957100000)","DT":"Date(1781957100000+0000)","Value":118,"Trend":"Flat"}]""")),
            publisher.Object,
            clock);

        await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        published.Should().HaveCount(2).And.OnlyContain(sg =>
            sg.CreatedAt == Instant.UtcDateTime && sg.ModifiedAt == Instant.UtcDateTime);
    }

    /// <summary>
    /// The store skips a reading whose legacy id a stored row carries, so a second sync of the same
    /// readings stores nothing new only while each keeps its legacy id.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSameReadings_PublishesUnderTheSameLegacyIds()
    {
        var clock = new FakeTimeProvider(Instant);
        var publisher = new Mock<IConnectorPublisher>();
        var glucose = new Mock<IGlucosePublisher>();
        var published = new List<List<SensorGlucose>>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => published.Add(records.ToList()))
            .ReturnsAsync(true);
        var service = Service(
            (_, _) => Task.FromResult(Json(
                """[{"WT":"Date(1781956800000)","ST":"Date(1781956800000)","DT":"Date(1781956800000+0000)","Value":120,"Trend":"Flat"}]""")),
            publisher.Object,
            clock);

        await service.SyncDataAsync(Request(), Config(), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        published.Should().HaveCount(2);
        published[0].Single().LegacyId.Should().Be("dexcom_Date(1781956800000)");
        published[1].Single().LegacyId.Should().Be(published[0].Single().LegacyId);
        published[1].Single().Id.Should().NotBe(published[0].Single().Id);
    }

    /// <summary>
    /// A second scheduled run asks Share only for what came after the first run's newest reading,
    /// less the catch-up overlap.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_SecondRunAsksOnlyFromTheFirstRunsNewestReading()
    {
        var clock = new FakeTimeProvider(Instant);
        var publisher = new Mock<IConnectorPublisher>();
        var glucose = new Mock<IGlucosePublisher>();
        DateTime? newest = null;
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());
        glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => newest);
        glucose
            .Setup(g => g.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                (records, _, _, _) => newest = DateTimeOffset.FromUnixTimeMilliseconds(records.Max(r => r.Mills)).UtcDateTime)
            .ReturnsAsync(true);
        var readingAt = Instant.AddMinutes(-10).ToUnixTimeMilliseconds();
        var queries = new List<string>();
        var service = Service((request, _) =>
        {
            queries.Add(request.RequestUri!.Query);
            return Task.FromResult(Json(
                $$"""[{"WT":"Date({{readingAt}})","ST":"Date({{readingAt}})","DT":"Date({{readingAt}}+0000)","Value":120,"Trend":"Flat"}]"""));
        }, publisher.Object, clock);

        await service.SyncDataAsync(Config(), CancellationToken.None);
        await service.SyncDataAsync(Config(), CancellationToken.None);

        queries.Should().HaveCount(2);
        queries[1].Should().Contain("minutes=15").And.Contain("maxCount=3");
    }

    private static HttpResponseMessage Readings(params IEnumerable<DateTimeOffset> at) =>
        Json($"[{string.Join(',', at.Select(time => $$"""{"WT":"Date({{time.ToUnixTimeMilliseconds()}})","Value":120,"Trend":"Flat"}"""))}]");

    /// <summary>What Share holds, answered as Share does: the newest first, within the asked minutes and count.</summary>
    private static HttpResponseMessage AnswerOf(IEnumerable<DateTimeOffset> atShare, HttpRequestMessage request, TimeProvider clock)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var from = clock.GetUtcNow().AddMinutes(-int.Parse(query["minutes"]!, CultureInfo.InvariantCulture));
        return Readings(atShare.Where(at => at >= from).OrderDescending()
            .Take(int.Parse(query["maxCount"]!, CultureInfo.InvariantCulture)));
    }

    /// <summary>The state of a site that has read the account of <see cref="Config"/> for a month.</summary>
    private static InMemoryConnectorStateStore KnownAccount() => new()
    {
        Vendor =
        {
            [AccountRead.VendorStateKey] = JsonSerializer.SerializeToNode(
                new AccountRead(HashUtils.Sha256Hex(Config().Username), Instant.UtcDateTime.AddDays(-30)))!,
        },
    };

    private static List<DateTimeOffset> TimesIn(StoringConnectorPublisher store) =>
        [.. store.Stored.Values.Cast<SensorGlucose>().Select(reading => new DateTimeOffset(reading.Timestamp)).Order()];

    /// <summary>
    /// The phone fills a gap after the signal returns, behind a reading that is stored already. Its readings are stored
    /// within the look-back interval, those at both ends of the gap included.
    /// </summary>
    [Fact]
    public async Task ReadingsThatReachShareBehindANewerOne_AreStoredWithinTheHour()
    {
        var clock = new FakeTimeProvider(Instant);
        var store = new StoringConnectorPublisher(KnownAccount());
        List<DateTimeOffset> atShare = [Instant.AddMinutes(-125), Instant.AddMinutes(-5)];
        var service = Service((request, _) => Task.FromResult(AnswerOf(atShare, request, clock)), store, clock);

        (await service.SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();
        store.Watermark = Instant.AddMinutes(-5).UtcDateTime;

        atShare.AddRange(Enumerable.Range(2, 23).Select(n => Instant.AddMinutes(-5 * n)));
        for (var run = 0; run < 12; run++)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            atShare.Add(clock.GetUtcNow());
            (await service.SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();
            store.Watermark = clock.GetUtcNow().UtcDateTime;
        }

        TimesIn(store).Should().Equal(atShare.Order());
    }

    /// <summary>A whole day is asked for once an hour. Every other run asks from the newest stored reading.</summary>
    [Fact]
    public async Task ScheduledSyncs_ReadTheWholeDayOnceAnHour()
    {
        var clock = new FakeTimeProvider(Instant);
        var store = new StoringConnectorPublisher(KnownAccount()) { Watermark = Instant.AddMinutes(-5).UtcDateTime };
        var minutes = new List<string?>();
        var service = Service((request, _) =>
        {
            minutes.Add(HttpUtility.ParseQueryString(request.RequestUri!.Query)["minutes"]);
            return Task.FromResult(Json("[]"));
        }, store, clock);

        await service.SyncDataAsync(Config(), CancellationToken.None);
        clock.Advance(DexcomConstants.LookBackInterval - TimeSpan.FromMinutes(1));
        store.Watermark = clock.GetUtcNow().UtcDateTime.AddMinutes(-5);
        await service.SyncDataAsync(Config(), CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.SyncDataAsync(Config(), CancellationToken.None);

        minutes.Should().Equal("1440", "10", "1440");
    }

    /// <summary>
    /// A reading Share dates a little differently the second time is the stored one, while a single missing reading
    /// between two stored ones is a gap. A new reading is stored however near the newest one is.
    /// </summary>
    [Fact]
    public async Task ALateReading_IsStoredOnlyWhereNoneIsHeld()
    {
        var clock = new FakeTimeProvider(Instant);
        var store = new StoringConnectorPublisher(KnownAccount());
        List<DateTimeOffset> atShare = [Instant.AddMinutes(-40), Instant.AddMinutes(-30), Instant.AddMinutes(-10)];
        var service = Service((request, _) => Task.FromResult(AnswerOf(atShare, request, clock)), store, clock);
        await service.SyncDataAsync(Config(), CancellationToken.None);
        store.Watermark = Instant.AddMinutes(-10).UtcDateTime;

        clock.Advance(DexcomConstants.LookBackInterval);
        atShare =
        [
            Instant.AddMinutes(-40) + TimeSpan.FromSeconds(50), Instant.AddMinutes(-35),
            Instant.AddMinutes(-30) - TimeSpan.FromSeconds(50), Instant.AddMinutes(-9),
        ];
        await service.SyncDataAsync(Config(), CancellationToken.None);

        TimesIn(store).Should().Equal(
            Instant.AddMinutes(-40), Instant.AddMinutes(-35), Instant.AddMinutes(-30), Instant.AddMinutes(-10), Instant.AddMinutes(-9));
    }

    /// <summary>The settings name another account. Its readings can be another person's, so they fill no gap from before.</summary>
    [Fact]
    public async Task AnotherAccount_FillsNoGapFromBeforeIt()
    {
        var clock = new FakeTimeProvider(Instant);
        var state = KnownAccount();
        state.Vendor[AccountRead.VendorStateKey] = JsonSerializer.SerializeToNode(
            new AccountRead(HashUtils.Sha256Hex("before@example.com"), Instant.UtcDateTime.AddDays(-30)))!;
        var store = new StoringConnectorPublisher(state) { Watermark = Instant.AddMinutes(-5).UtcDateTime };
        List<DateTimeOffset> atShare = [Instant.AddMinutes(-60), Instant.AddMinutes(-1)];
        var service = Service((request, _) => Task.FromResult(AnswerOf(atShare, request, clock)), store, clock);
        await service.SyncDataAsync(Config(), CancellationToken.None);

        atShare.AddRange([Instant.AddMinutes(20), Instant.AddMinutes(55)]);
        store.Watermark = Instant.AddMinutes(55).UtcDateTime;
        clock.Advance(DexcomConstants.LookBackInterval);
        await service.SyncDataAsync(Config(), CancellationToken.None);

        TimesIn(store).Should().Equal(Instant.AddMinutes(-1), Instant.AddMinutes(20), Instant.AddMinutes(55));
    }

    /// <summary>A look-back that fails is not repeated by the next run, which reads the new readings alone.</summary>
    [Fact]
    public async Task ALookBackThatFails_DoesNotHoldBackTheNextRunsReadings()
    {
        var clock = new FakeTimeProvider(Instant);
        var store = new StoringConnectorPublisher(KnownAccount()) { Watermark = Instant.AddMinutes(-5).UtcDateTime };
        var service = Service((request, _) => Task.FromResult(
            request.RequestUri!.Query.Contains("minutes=1440", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : Readings(Instant)), store, clock);

        (await service.SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeFalse();
        clock.Advance(TimeSpan.FromMinutes(5));
        (await service.SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();

        TimesIn(store).Should().Equal(Instant);
    }

    /// <summary>A range a person asked for is read as asked, and leaves the look-back to the scheduled runs.</summary>
    [Fact]
    public async Task ARange_DoesNotLookBack()
    {
        var clock = new FakeTimeProvider(Instant);
        var store = new StoringConnectorPublisher(KnownAccount()) { Watermark = Instant.AddMinutes(-5).UtcDateTime };
        var minutes = new List<string?>();
        var service = Service((request, _) =>
        {
            minutes.Add(HttpUtility.ParseQueryString(request.RequestUri!.Query)["minutes"]);
            return Task.FromResult(Json("[]"));
        }, store, clock);

        await service.SyncDataAsync(
            new SyncRequest { From = Instant.UtcDateTime.AddHours(-2), To = Instant.UtcDateTime }, Config(), CancellationToken.None);
        await service.SyncDataAsync(Config(), CancellationToken.None);

        minutes.Should().Equal("120", "1440");
    }

    /// <summary>
    /// A scheduled run with glucose switched off has nothing to fetch, so it succeeds, calls nothing at
    /// Share and reads no resume point.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_GlucoseOff_SucceedsWithoutAVendorCallOrAResumePoint()
    {
        var glucose = new Mock<IGlucosePublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        var calls = 0;
        var service = Service(
            (_, _) =>
            {
                calls++;
                return Task.FromResult(Json("[]"));
            },
            publisher.Object);
        var config = Config();
        config.SyncGlucose = false;

        var result = await service.SyncDataAsync(config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        calls.Should().Be(0);
        glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>A read that failed for good is not an answer of no new readings.</summary>
    [Fact]
    public async Task SyncDataAsync_ShareRefusesTheRead_FailsAndCountsNothing()
    {
        var service = Service((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.FetchFailed);
        result.ItemsSynced.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_AnAnswerThatDoesNotParse_FailsAndCountsNothing()
    {
        var service = Service((_, _) => Task.FromResult(Json("<html></html>")));

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        result.ItemsSynced.Should().BeEmpty();
    }

    /// <summary>Share sends a trend as a number or as a name.</summary>
    [Theory]
    [InlineData("1", GlucoseDirection.DoubleUp)]
    [InlineData("4", GlucoseDirection.Flat)]
    [InlineData("6", GlucoseDirection.SingleDown)]
    [InlineData("\"FortyFiveDown\"", GlucoseDirection.FortyFiveDown)]
    [InlineData("\"DoubleUp\"", GlucoseDirection.DoubleUp)]
    [InlineData("0", GlucoseDirection.None)]
    [InlineData("9", GlucoseDirection.RateOutOfRange)]
    [InlineData("10", GlucoseDirection.NotComputable)]
    [InlineData("12", GlucoseDirection.NotComputable)]
    [InlineData("\"4\"", GlucoseDirection.Flat)]
    [InlineData("\"12\"", GlucoseDirection.NotComputable)]
    [InlineData("\"Sideways\"", GlucoseDirection.NotComputable)]
    [InlineData("null", GlucoseDirection.NotComputable)]
    public async Task SyncDataAsync_ReadsTheTrend(string trend, GlucoseDirection expected)
    {
        var (_, stored) = await SyncAsync(_ => Json(
            $$"""[{"WT":"Date(1781956800000)","Value":120,"Trend":{{trend}}}]"""));

        stored.Should().ContainSingle().Which.Direction.Should().Be(expected);
    }

    /// <summary>39 is what Share sends for LOW, so it is kept.</summary>
    [Fact]
    public async Task SyncDataAsync_EntriesWithoutAValueOrATime_AreNotReadings()
    {
        var (_, stored) = await SyncAsync(_ => Json(
            """
            [{"WT":"Date(1781956800000)","Value":39,"Trend":4},
             {"WT":"Date(1781957100000)","Value":0,"Trend":4},
             {"WT":"Date(1781957400000)","Trend":4},
             {"WT":"soon","Value":120,"Trend":4},
             {"Value":121,"Trend":4}]
            """));

        stored.Should().ContainSingle().Which.Should().Match<SensorGlucose>(sg =>
            sg.Mgdl == 39 && sg.Mills == 1781956800000);
    }

    [Fact]
    public async Task SyncDataAsync_ShareIsBusyOnce_AsksAgain()
    {
        var (result, stored) = await SyncAsync(call => call == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
            : Json("""[{"WT":"Date(1781956800000)","Value":120,"Trend":4}]"""));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        stored.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_ShareStaysBusy_FailsTheRunAfterEveryAttempt()
    {
        var calls = 0;
        var (result, _) = await SyncAsync(call =>
        {
            calls = call;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        result.Success.Should().BeFalse();
        calls.Should().Be(3);
    }

    private static async Task<(SyncResult Result, IReadOnlyList<SensorGlucose> Stored)> SyncAsync(
        Func<int, HttpResponseMessage> answer)
    {
        var store = new StoringConnectorPublisher(KnownAccount());
        var calls = 0;
        var service = Service((_, _) => Task.FromResult(answer(++calls)), store);

        var result = await service.SyncDataAsync(Request(), Config(), CancellationToken.None);

        return (result, [.. store.Stored.Values.OfType<SensorGlucose>()]);
    }

    private static readonly DateTimeOffset Instant = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static SyncRequest Request() => new() { DataTypes = [SyncDataType.Glucose] };

    private static DexcomConnectorConfiguration Config() =>
        new() { Username = "someone@example.com", Password = "hunter2", Server = "US" };

    private static DexcomConnectorService Service(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> glucose,
        IConnectorPublisher? publisher = null,
        TimeProvider? clock = null,
        SignIns? signIns = null)
    {
        var resolver = new ConnectorServerResolver<DexcomConnectorConfiguration>(
            new Dictionary<string, string> { ["US"] = DexcomConstants.Servers.Us },
            config => ((DexcomConnectorConfiguration)config).Server,
            null);

        return new DexcomConnectorService(
            new HttpClient(new GlucoseHandler(glucose)),
            resolver,
            NullLogger<DexcomConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInTokenProvider(resolver, signIns ?? new SignIns()),
            clock ?? TimeProvider.System,
            publisher);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class GlucoseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> glucose)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri?.AbsolutePath.Contains(GlucosePath, StringComparison.OrdinalIgnoreCase) == true
                ? glucose(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>The Share logins of one test: the first <see cref="Accepted"/> each issue a new session.</summary>
    private sealed class SignIns
    {
        public int Accepted { get; init; } = int.MaxValue;

        public int Count { get; set; }
    }

    /// <summary>Stands in for a completed Share login.</summary>
    private sealed class SignedInTokenProvider(
        IConnectorServerResolver<DexcomConnectorConfiguration> resolver, SignIns signIns)
        : DexcomAuthTokenProvider(
            new HttpClient(),
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<DexcomAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            DexcomConnectorConfiguration config, CancellationToken cancellationToken)
        {
            if (++signIns.Count <= signIns.Accepted)
                return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                    ($"session-{signIns.Count}", DateTime.UtcNow.AddHours(24), null));

            RecordSignInRefused(ConnectorSyncReason.SignInAccountLocked);
            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
                (null, DateTime.MinValue, null));
        }
    }
}
