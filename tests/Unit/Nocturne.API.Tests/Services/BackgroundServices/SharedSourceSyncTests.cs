using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Dexcom;
using Nocturne.Connectors.Dexcom.Configurations;
using Nocturne.Connectors.Dexcom.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// Many Dexcom Share connections of one process, each synced by the real poller, connector and client chain
/// over hours of a fake clock, against a stand-in for Dexcom Share that limits by address.
/// </summary>
public class SharedSourceSyncTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Cadence = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Simulated = TimeSpan.FromHours(3);

    /// <summary>Everything is synced once within this, so only later readings are measured.</summary>
    private static readonly TimeSpan WarmUp = TimeSpan.FromMinutes(15);

    private const int Connections = 45;

    public static TheoryData<string, bool> Limits => new()
    {
        { "window", false },
        { "window", true },
        { "bucket", false },
        { "bucket", true },
    };

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task WithRoomForOneRequestEachPerInterval_EveryReadingArrivesWithinTenMinutes(string kind, bool sendsRetryAfter)
    {
        var world = new World(Connections, new AddressLimit(kind, Connections, sendsRetryAfter));

        await world.RunAsync(Simulated);

        world.Share.Refused.Should().BePositive("the limit has to have been met for the test to say anything");
        world.LongestWait().Should().BeLessThan(TimeSpan.FromMinutes(10));
        world.FailuresShown.Should().Be(0, "no reading was 15 minutes old");
    }

    /// <summary>
    /// A process that starts again signs in every connection at once, at three requests each, which the limit
    /// has no room for. None is left behind while it catches up.
    /// </summary>
    [Theory]
    [InlineData("window", false, 1)]
    [InlineData("window", true, 1)]
    [InlineData("bucket", true, 1)]
    [InlineData("bucket", true, 17)]
    [InlineData("bucket", false, 1)]
    [InlineData("bucket", false, 2)]
    [InlineData("bucket", false, 4)]
    public async Task AfterARestart_EveryConnectionSignsInAndIsThenOnTime(string kind, bool sendsRetryAfter, int seed)
    {
        var world = new World(Connections, new AddressLimit(kind, Connections, sendsRetryAfter), signedIn: false, seed: seed);

        await world.RunAsync(Simulated);

        world.LongestWait(after: TimeSpan.FromMinutes(45)).Should().BeLessThan(TimeSpan.FromMinutes(10));
    }

    /// <summary>
    /// The turns of an open address keep the syncs apart and take nothing else: a reading waits no more than
    /// a round of the slots longer than it would without them.
    /// </summary>
    [Fact]
    public async Task AtAnAddressWithoutALimit_TheTurnsDelayNoReadingByMoreThanARound()
    {
        var paced = new World(Connections, limit: null);
        var before = new World(Connections, limit: null, paced: false);

        await paced.RunAsync(TimeSpan.FromHours(1));
        await before.RunAsync(TimeSpan.FromHours(1));

        paced.LongestWait().Should().BeLessThan(before.LongestWait() + TimeSpan.FromSeconds(40));
        paced.Share.Asked.Should().HaveCountGreaterThan(before.Share.Asked.Count * 9 / 10, "it asks about as often");
    }

    /// <summary>
    /// A limit of an account is that account's, however many have one: the others go on as at an open address
    /// after a short time.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task AccountsRefusedForHours_SlowNoOther(int limited)
    {
        var world = new World(Connections, limit: null);
        world.Share.AnswerFirst = (person, now) =>
            person <= limited && now > Start.AddMinutes(20) ? ShareStandIn.TooMany(null) : null;

        await world.RunAsync(Simulated);

        world.LongestWait(limited).Should().BeLessThan(TimeSpan.FromMinutes(8));
        world.LongestWait(limited, after: TimeSpan.FromMinutes(60)).Should().BeLessThan(TimeSpan.FromMinutes(2));
        world.FailuresShownTo(1).Should().BePositive("its readings are older than 15 minutes");
        world.Share.Asked.Count(a => a.Person == 1 && a.Refused).Should().BeLessThan(40, "it asks less and less often");
    }

    /// <summary>
    /// Accounts that stay limited at an address that is limited too come back again and again, and take no
    /// more of its room than their own.
    /// </summary>
    [Theory]
    [InlineData(3, 1)]
    [InlineData(5, 1)]
    [InlineData(5, 2)]
    public async Task AccountsRefusedForHoursAtALimitedAddress_LeaveEveryoneElseAReadingInTenMinutes(int limited, int seed)
    {
        var world = new World(Connections, new AddressLimit("bucket", Connections, sendsRetryAfter: false), seed: seed);
        world.Share.AnswerFirst = (person, _) => person <= limited ? ShareStandIn.TooMany(null) : null;

        await world.RunAsync(Simulated);

        world.LongestWait(limited).Should().BeLessThan(TimeSpan.FromMinutes(10));
    }

    /// <summary>
    /// Accounts that are limited half of the time look most like an address that is. Everyone else still gets
    /// each reading at most a short hold later than without the pace.
    /// </summary>
    [Theory]
    [InlineData(2, 10, null)]
    [InlineData(4, 10, null)]
    [InlineData(8, 15, 300)]
    public async Task AccountsRefusedNowAndThen_SlowTheOthersByNoMoreThanAShortHold(
        int limited, int cycleMinutes, int? retryAfterSeconds)
    {
        async Task<TimeSpan> LongestWaitAsync(bool paced)
        {
            var world = new World(Connections, limit: null, paced);
            world.Share.AnswerFirst = (person, now) =>
                person <= limited && ((now - Start).TotalMinutes + person * 2) % cycleMinutes < cycleMinutes / 2.0
                    ? ShareStandIn.TooMany(retryAfterSeconds is { } wait ? TimeSpan.FromSeconds(wait) : null)
                    : null;
            await world.RunAsync(Simulated);
            return world.LongestWait(limited);
        }

        (await LongestWaitAsync(paced: true)).Should()
            .BeLessThan(await LongestWaitAsync(paced: false) + TimeSpan.FromSeconds(90));
    }

    /// <summary>
    /// How long a source answers a connection that is alone with a 429, in seconds, and the
    /// <c>Retry-After</c> it sends, which need not be honest.
    /// </summary>
    public static TheoryData<int, int?> LimitsOfOne => new()
    {
        { 0, null }, { 10, null }, { 100, null }, { 320, null }, { 1500, null },
        { 10, 10 }, { 45, 60 }, { 300, 3600 }, { 700, 5 },
    };

    [Theory]
    [MemberData(nameof(LimitsOfOne))]
    public async Task AConnectionThatIsAlone_SyncsExactlyAsWithoutThePace(int limitedSeconds, int? retryAfterSeconds)
    {
        async Task<World> SyncAsync(bool paced)
        {
            var world = new World(1, limit: null, paced);
            var from = Start.AddMinutes(20);
            world.Share.AnswerFirst = (_, now) => now >= from && now < from.AddSeconds(limitedSeconds)
                ? ShareStandIn.TooMany(retryAfterSeconds is { } wait ? TimeSpan.FromSeconds(wait) : null)
                : null;
            await world.RunAsync(TimeSpan.FromHours(1.5));
            return world;
        }

        var paced = await SyncAsync(paced: true);
        var before = await SyncAsync(paced: false);

        paced.Share.Asked.Should().Equal(before.Share.Asked);
        paced.Arrivals(1).Should().Equal(before.Arrivals(1));
    }

    private sealed class AddressLimit(string kind, int perInterval, bool sendsRetryAfter)
    {
        private long _window = -1;
        private int _used;
        private double _tokens;
        private DateTimeOffset _filledAt = Start;

        /// <summary>Whether a request is let in, or what the refusal says to wait.</summary>
        public (bool Allowed, TimeSpan? RetryAfter) Ask(DateTimeOffset now)
        {
            if (kind == "window")
            {
                var window = now.UtcTicks / Cadence.Ticks;
                if (window != _window)
                    (_window, _used) = (window, 0);
                if (_used < perInterval)
                {
                    _used++;
                    return (true, null);
                }

                return (false, Wait(new DateTimeOffset((window + 1) * Cadence.Ticks, TimeSpan.Zero) - now));
            }

            const double burst = 5;
            var perToken = Cadence / perInterval;
            _tokens = Math.Min(burst, _tokens + (now - _filledAt) / perToken);
            _filledAt = now;
            if (_tokens >= 1)
            {
                _tokens--;
                return (true, null);
            }

            return (false, Wait((1 - _tokens) * perToken));
        }

        private TimeSpan? Wait(TimeSpan wait) =>
            sendsRetryAfter ? TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)) : null;
    }

    /// <summary>Dexcom Share as the connector sees it; the session id of a request names the person.</summary>
    private sealed class ShareStandIn(TimeProvider clock, AddressLimit? limit) : HttpMessageHandler
    {
        public List<(int Person, DateTimeOffset At, bool Refused)> Asked { get; } = [];

        public Func<int, DateTimeOffset, HttpResponseMessage?>? AnswerFirst { get; set; }

        public int Refused => Asked.Count(a => a.Refused);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var isRead = query["sessionID"] is not null;
            var body = AuthTokenProviderBase<DexcomConnectorConfiguration>.ReadJsonString;
            var sent = await request.Content!.ReadAsStringAsync(cancellationToken);
            var person = int.Parse(
                query["sessionID"] ?? body(sent, "accountName") ?? body(sent, "accountId")!, CultureInfo.InvariantCulture);

            if (AnswerFirst?.Invoke(person, now) is { } answer)
            {
                Asked.Add((person, now, answer.StatusCode == HttpStatusCode.TooManyRequests));
                return answer;
            }

            if (limit?.Ask(now) is { Allowed: false } refusal)
            {
                Asked.Add((person, now, true));
                return TooMany(refusal.RetryAfter);
            }

            Asked.Add((person, now, false));
            // The account id and the session id of a person are both the person's number.
            if (!isRead)
                return FakeHttpHandler.Json($"\"{person}\"");

            var oldest = now.AddMinutes(-int.Parse(query["minutes"]!, CultureInfo.InvariantCulture));
            var readings = Readings(person, now)
                .TakeWhile(taken => taken > oldest)
                .Select(taken => new { WT = $"Date({taken.ToUnixTimeMilliseconds()})", Value = 120, Trend = "Flat" });
            return FakeHttpHandler.Json(JsonSerializer.Serialize(readings));
        }

        public static HttpResponseMessage TooMany(TimeSpan? retryAfter)
        {
            var response = FakeHttpHandler.Status(HttpStatusCode.TooManyRequests);
            if (retryAfter is { } wait)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
            return response;
        }

        /// <summary>What the cloud holds for the person at <paramref name="now"/>, newest first.</summary>
        public static IEnumerable<DateTimeOffset> Readings(int person, DateTimeOffset now)
        {
            for (var n = (long)Math.Floor((now - Start - Phase(person)) / Cadence); ; n--)
            {
                var taken = Start + Phase(person) + n * Cadence;
                if (UploadedAt(person, taken) <= now)
                    yield return taken;
            }
        }

        private static TimeSpan Phase(int person) => TimeSpan.FromSeconds(person * 127 % 300);

        /// <summary>Most phones upload within seconds, and each fifth reading is minutes late.</summary>
        public static DateTimeOffset UploadedAt(int person, DateTimeOffset taken)
        {
            var n = (taken - Start - Phase(person)).Ticks / Cadence.Ticks;
            return taken.AddSeconds((n * 7 + person * 3) % 5 == 0 ? 170 : 8);
        }
    }

    /// <summary>The connections, their stores and the job ledger's due times.</summary>
    private sealed class World
    {
        private readonly WatchedClock _clock = new();
        private readonly SourcePace _pace;
        private readonly bool _paced;
        private readonly bool _signedIn;
        private readonly Poller _poller;
        private readonly List<Person> _people;

        /// <param name="connections">How many people sync.</param>
        /// <param name="limit">The stand-in's limit; null for none.</param>
        /// <param name="paced">Whether the client chain holds the pace's handler, without which the pace knows no address.</param>
        /// <param name="signedIn">Whether each person holds a session already.</param>
        /// <param name="seed">Seeds the chance in the waits.</param>
        public World(int connections, AddressLimit? limit, bool paced = true, bool signedIn = true, int seed = 7751)
        {
            _paced = paced;
            _signedIn = signedIn;
            var random = new Random(seed);
            _pace = new SourcePace(_clock, random.NextDouble);
            Share = new ShareStandIn(_clock, limit);
            _poller = new Poller(_clock);
            _people = [.. Enumerable.Range(1, connections).Select(NewPerson)];
        }

        public ShareStandIn Share { get; }

        /// <summary>How often a person was shown a failed connection after the <see cref="WarmUp"/>.</summary>
        public int FailuresShown => _people.Sum(p => p.FailuresShown);

        public int FailuresShownTo(int person) => _people[person - 1].FailuresShown;

        /// <summary>
        /// The longest a reading that the source held was not stored, those that never were included, of
        /// everyone but the first <paramref name="limited"/>.
        /// </summary>
        public TimeSpan LongestWait(int limited = 0, TimeSpan? after = null)
        {
            var now = _clock.GetUtcNow();
            return _people.SelectMany((person, index) => ShareStandIn.Readings(index + 1, now)
                    .TakeWhile(taken => taken > Start + (after ?? WarmUp))
                    .Where(_ => index >= limited)
                    .Select(taken => person.Arrived.GetValueOrDefault(taken, now) - ShareStandIn.UploadedAt(index + 1, taken)))
                .Max();
        }

        /// <summary>When each reading of the person was stored.</summary>
        public IReadOnlyDictionary<DateTimeOffset, DateTimeOffset> Arrivals(int person) => _people[person - 1].Arrived;

        public async Task RunAsync(TimeSpan length)
        {
            var end = Start + length;
            while (_people.MinBy(p => p.Due)! is var next && next.Due < end)
            {
                var poll = JobScheduler.PollInterval.Ticks;
                var claimed = new DateTimeOffset((next.Due.UtcTicks + poll - 1) / poll * poll, TimeSpan.Zero);
                if (claimed > _clock.GetUtcNow())
                    _clock.SetUtcNow(claimed);

                var run = _poller.RunAsync(
                    new JobRun(next.Tenant, null, 0, next.Services, _clock.GetUtcNow()), CancellationToken.None);
                while (!run.IsCompleted)
                {
                    if (_clock.IsWaitedOn)
                        _clock.Advance(TimeSpan.FromSeconds(1));
                    else
                        await Task.Yield();
                }

                next.Due = (await run).Should().BeOfType<JobOutcome.Resumed>().Subject.NextDueAt;
            }
        }

        private Person NewPerson(int id)
        {
            var tenantId = new Guid(id, 0, 0, new byte[8]);
            var person = new Person { Tenant = new TenantContext(tenantId, $"person-{id}", "Person", true, false) };

            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(_pace);
            services.AddSingleton(new CachedAddressResolver(
                (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("203.0.113.1")]), _clock));
            services.AddSingleton(Mock.Of<ITenantAccessor>(a => a.IsResolved && a.TenantId == tenantId && a.Context == person.Tenant));
            services.AddSingleton<IRetryDelayStrategy>(new ClockedDelays(_clock));
            new DexcomConnectorInstaller().Install(services, new ConfigurationBuilder().Build());
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder =>
                {
                    builder.PrimaryHandler = Share;
                    if (_paced)
                        return;
                    foreach (var handler in builder.AdditionalHandlers.Where(h => h.GetType().Name == "SourcePaceHandler").ToList())
                        builder.AdditionalHandlers.Remove(handler);
                }));
            services.AddSingleton(new StoredSignInHolds(_clock).Open());
            services.AddSingleton<IConnectorSignInNotices>(new RecordingSignInNotices());
            services.AddSingleton<IConnectorConfigurationLoader<DexcomConnectorConfiguration>>(new Loader(id));

            var configurations = new Mock<IConnectorConfigurationService>();
            configurations
                .Setup(c => c.UpdateHealthStateAsync(
                    It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                    It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), false,
                    It.IsAny<CancellationToken>()))
                .Callback(() => person.FailuresShown += _clock.GetUtcNow() > Start + WarmUp ? 1 : 0)
                .Returns(Task.CompletedTask);
            DateTime? worked = null;
            configurations
                .Setup(c => c.UpdateHealthStateAsync(
                    It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsNotNull<DateTime?>(), It.IsAny<string?>(),
                    It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(),
                    It.IsAny<CancellationToken>()))
                .Callback(() => worked = _clock.GetUtcNow().UtcDateTime)
                .Returns(Task.CompletedTask);
            configurations.Setup(c => c.GetHealthStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ConnectorHealthStateDto { LastSuccessfulSync = worked });
            services.AddSingleton(configurations.Object);

            var glucose = new Mock<IGlucosePublisher>();
            glucose.Setup(g => g.GetLatestSensorGlucoseTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => person.Newest);
            glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => person.Newest);
            glucose.Setup(g => g.PublishSensorGlucoseAsync(
                    It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) =>
                {
                    foreach (var record in records)
                        person.Arrived.TryAdd(new DateTimeOffset(record.Timestamp, TimeSpan.Zero), _clock.GetUtcNow());
                })
                .ReturnsAsync(true);
            services.AddSingleton(glucose.Object);
            services.AddSingleton(Mock.Of<IConnectorPublisher>(p => p.IsAvailable && p.Glucose == glucose.Object));

            person.Services = services.BuildServiceProvider();
            if (_signedIn)
                person.Services.GetRequiredService<IConnectorTokenCache>().SetAsync(
                    "Dexcom", tenantId, new ConnectorSession(id.ToString(CultureInfo.InvariantCulture), DateTime.MaxValue));
            return person;
        }
    }

    /// <summary>The poller, with the chance in its alignment fixed so that two worlds can be compared.</summary>
    private sealed class Poller(TimeProvider clock)
        : ConnectorBackgroundService<DexcomConnectorService, DexcomConnectorConfiguration>(
            new ConnectorSyncBudget(), Mock.Of<IJobLedger>(),
            NullLogger<ConnectorBackgroundService<DexcomConnectorService, DexcomConnectorConfiguration>>.Instance, clock)
    {
        protected override async Task<DateTime?> GetAlignedSyncTimeAsync(
            IServiceProvider scopeProvider, DexcomConnectorConfiguration config, DateTime now, CancellationToken cancellationToken) =>
            await scopeProvider.GetRequiredService<IGlucosePublisher>()
                .GetLatestSensorGlucoseTimestampAsync("", now, cancellationToken) is { } reading
                ? SensorSyncAlignment.NextSyncAt(reading, Cadence, now, 0.5)
                : null;
    }

    /// <summary>A fake clock that says when a run waits on it, so that time moves only then.</summary>
    private sealed class WatchedClock() : FakeTimeProvider(SharedSourceSyncTests.Start)
    {
        /// <summary>The deadlines every run arms and none here meets.</summary>
        private static readonly TimeSpan[] Deadlines =
            [ConnectorRunLimits.PerTenantSyncTimeout, ConnectorRunLimits.BackfillBudgetFor(ConnectorRunLimits.PerTenantSyncTimeout)];

        private int _waits;

        public bool IsWaitedOn => Volatile.Read(ref _waits) > 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime <= TimeSpan.Zero || Deadlines.Contains(dueTime))
                return base.CreateTimer(callback, state, dueTime, period);

            var timer = base.CreateTimer(fired =>
            {
                Interlocked.Decrement(ref _waits);
                callback(fired);
            }, state, dueTime, period);
            Interlocked.Increment(ref _waits);
            return timer;
        }
    }

    private sealed class Person
    {
        public required TenantContext Tenant { get; init; }
        public IServiceProvider Services { get; set; } = null!;
        public DateTimeOffset Due { get; set; } = Start;
        public Dictionary<DateTimeOffset, DateTimeOffset> Arrived { get; } = [];
        public DateTime? Newest => Arrived.Count == 0 ? null : Arrived.Keys.Max().UtcDateTime;
        public int FailuresShown { get; set; }
    }

    private sealed class Loader(int id) : IConnectorConfigurationLoader<DexcomConnectorConfiguration>
    {
        public Task<DexcomConnectorConfiguration> LoadForTenantAsync(CancellationToken ct) =>
            Task.FromResult(new DexcomConnectorConfiguration { Enabled = true, Username = id.ToString(CultureInfo.InvariantCulture), Password = "secret" });
    }

    private sealed class ClockedDelays(TimeProvider clock) : IRetryDelayStrategy
    {
        public Task ApplyRetryDelayAsync(int attemptNumber, CancellationToken cancellationToken) =>
            Task.Delay(TimeSpan.FromSeconds(30) * Math.Pow(2, attemptNumber), clock, cancellationToken);
    }
}
