using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>This instance's relay services over an in-memory registration, against a <see cref="FakeRelay"/>.</summary>
internal sealed class RelayRig : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    public RelayRig()
    {
        Time = new TimerObservingClock(Start);
        Relay = new FakeRelay(Time);
        Store = new InMemoryRelayRegistrationStore();
        Options = Microsoft.Extensions.Options.Options.Create(new RelayOptions { BaseUrl = FakeRelay.BaseUrl });
        Client = new RelayClient(Relay, Options, Time);
        Entitlements = new RelayEntitlements(Store, Client, Options, Time, NullLogger<RelayEntitlements>.Instance);
        Wakeup = new RelayWakeup();
        var baseDomain = Microsoft.Extensions.Options.Options.Create(BaseDomain);
        Connector = new RelayConnector(
            Store, Client, Entitlements, Wakeup, OutageNotices, Options, baseDomain, Time, NullLogger<RelayConnector>.Instance);
        State = new RelayConnectionState(Time);
        SignIn = new RelaySignIn(
            Store, Entitlements, Providers.Object, SignInSwitch, Discovery, Options, baseDomain, Time, NullLogger<RelaySignIn>.Instance);
        Chat = new RelayChat(State, Time, ChatLog);
        Worker = new RelayWorker(
            Store, Connector, Entitlements, Client, Relay.SocketConnector, State, Wakeup, Chat, SignIn, Time, WorkerLog)
        {
            Jitter = () => 0.5,
        };
        PlanCheck = new RelayPlanCheck(Store, Entitlements, State, Wakeup, Time);
        Status = new RelayStatusReader(Store, Entitlements, State, Options, baseDomain, Providers.Object, Subjects.Object, SignInSwitch, Time);
        Sender = new RelayDiscordSender(Chat, Time, NullLogger<RelayDiscordSender>.Instance);
        Links = new RelayDiscordLinks(
            Store, DiscordStore, Client, Entitlements, Chat, Options, Time, NullLogger<RelayDiscordLinks>.Instance);
        DirectorySync = new RelayDirectorySync(Chat, DiscordStore, LinkNotices, Time, DirectoryLog);
    }

    /// <summary>The Discord accounts whose notices the directory sync cleared, as the relay took their links.</summary>
    public RecordingLinkNotices LinkNotices { get; } = new();

    internal sealed class RecordingLinkNotices : IRelayDiscordLinkNotices
    {
        public List<string> Cleared { get; } = [];

        public Task ClearLinkedAsync(string discordUserId, CancellationToken ct)
        {
            Cleared.Add(discordUserId);
            return Task.CompletedTask;
        }
    }

    public ListLogger<RelayDirectorySync> DirectoryLog { get; } = new();

    public ListLogger<RelayChat> ChatLog { get; } = new();

    public InMemoryRelayDiscordStore DiscordStore { get; } = new();
    public RelayDiscordSender Sender { get; }
    public RelayDiscordLinks Links { get; }
    public RelayDirectorySync DirectorySync { get; }

    public ListLogger<RelayWorker> WorkerLog { get; } = new();

    /// <summary>The sign-in broker's discovery document, which the worker keeps the relay row's cache of fresh.</summary>
    public StubDiscovery Discovery { get; } = new();

    /// <summary>Answers every request with <see cref="Body"/>, or with 503 while it is null, and counts them.</summary>
    internal sealed class StubDiscovery : HttpMessageHandler, IHttpClientFactory
    {
        public string? Body { get; set; } =
            """{"issuer":"https://relay.test/api/v1/signin","authorization_endpoint":"https://relay.test/api/v1/signin/authorize","idps_supported":["github","discord"]}""";

        public List<Uri> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(Body is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Body) });
        }
    }

    /// <summary>The <c>oidc_providers</c> rows, which the worker keeps the relay row of in step with the offer.</summary>
    public Mock<IOidcProviderRepository> Providers { get; } = new();

    /// <summary>The subjects, which the status counts the people who sign in only through the relay among.</summary>
    public Mock<ISubjectRepository> Subjects { get; } = new();

    public RelaySignIn SignIn { get; }

    /// <summary>The platform setting "Offer sign-in through Nocturne Relay", on until a test turns it off.</summary>
    public InMemoryRelaySignInSwitch SignInSwitch { get; } = new();

    /// <summary>The outage messages the connector clears on a disconnect; none here.</summary>
    public CountingOutageNotices OutageNotices { get; } = new();

    internal sealed class CountingOutageNotices : IRelayOutageNotices
    {
        public int Cleared { get; private set; }

        public Task ClearAsync(CancellationToken ct)
        {
            Cleared++;
            return Task.CompletedTask;
        }
    }

    /// <summary>The server's base domain, which a test may change before it connects.</summary>
    public BaseDomainOptions BaseDomain { get; } = new() { BaseDomain = "night.example" };
    public TimerObservingClock Time { get; }
    public FakeRelay Relay { get; }
    public InMemoryRelayRegistrationStore Store { get; }
    public IOptions<RelayOptions> Options { get; }
    public RelayClient Client { get; }
    public RelayEntitlements Entitlements { get; }
    public RelayWakeup Wakeup { get; }
    public RelayConnector Connector { get; }
    public RelayConnectionState State { get; }
    public RelayChat Chat { get; }
    public RelayWorker Worker { get; }
    public RelayStatusReader Status { get; }
    public RelayPlanCheck PlanCheck { get; }

    /// <summary>Connects through the device-code flow, approved at the first poll. Returns the instance id.</summary>
    public async Task<string> ConnectAsync(FakeRelay.TokenShape? plan = null)
    {
        (await Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        Relay.Decisions.Enqueue(FakeRelay.Approve);
        if (plan is not null)
            Relay.DefaultPlan = plan;
        await Connector.PollAsync(Store.Current.Pending!, CancellationToken.None);
        Store.Current.IsConnected.Should().BeTrue();
        return Store.Current.InstanceId!;
    }

    /// <summary>Ticks the worker until its socket opens and returns the relay's side of it.</summary>
    public async Task<RelaySocketPeer> OpenAsync()
    {
        await Worker.TickAsync(CancellationToken.None);
        if (!Relay.Sockets.Reader.TryRead(out var peer))
        {
            await Worker.TickAsync(CancellationToken.None);
            peer = await Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Eventually.DefaultPatience);
        }

        Worker.SessionTask.Should().NotBeNull();
        return peer;
    }

    /// <summary>Advances the clock a quarter second at a time, ticking the worker, until it opens a socket again.</summary>
    public async Task<RelaySocketPeer> ReconnectAsync()
    {
        for (var waited = TimeSpan.Zero; waited <= RelayWorker.MaxBackoff; waited += TimeSpan.FromMilliseconds(250))
        {
            if (Relay.Sockets.Reader.TryRead(out var peer))
                return peer;
            Time.Advance(TimeSpan.FromMilliseconds(250));
            await Worker.TickAsync(CancellationToken.None);
            await Task.Yield();
            if (Worker.SessionTask is { IsCompleted: false })
                return await Relay.Sockets.Reader.ReadAsync().AsTask().WaitAsync(Eventually.DefaultPatience);
        }

        throw new TimeoutException("The worker did not reconnect.");
    }

    /// <summary>
    /// Advances the clock by <paramref name="after"/>, the wait for the open socket's next ping, and
    /// returns once the session waits <paramref name="then"/> for the one after, or for this one to go
    /// out. Both are the relay's own heartbeat by default.
    /// </summary>
    public Task BeatAsync(TimeSpan? after = null, TimeSpan? then = null) =>
        UntilWaitingAsync(Time, then ?? FakeRelay.Heartbeat, () => Time.Advance(after ?? FakeRelay.Heartbeat));

    /// <summary>
    /// Runs <paramref name="step"/> and returns once a new wait of <paramref name="wait"/> on
    /// <paramref name="time"/> has begun. The clock may move only then: a wait that begins after the
    /// clock moved ends that much later.
    /// </summary>
    public static async Task UntilWaitingAsync(TimerObservingClock time, TimeSpan wait, Action step)
    {
        bool Matches(TimerSpec timer) => timer.DueTime == wait;
        var begun = time.Created(Matches);
        step();
        await time.WaitForCreatedAsync(begun + 1, Matches, $"a wait of {wait} to begin");
    }

    public static Task Until(
        Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string awaited = "") =>
        Eventually.UntilAsync(awaited, condition);

    public ValueTask DisposeAsync() => Relay.DisposeAsync();
}

/// <summary>An <see cref="IRelaySignInSwitch"/> held in memory.</summary>
internal sealed class InMemoryRelaySignInSwitch : IRelaySignInSwitch
{
    public bool On { get; set; } = true;

    public Task<bool> IsOnAsync(CancellationToken ct) => Task.FromResult(On);

    public Task SetAsync(bool on, CancellationToken ct)
    {
        On = on;
        return Task.CompletedTask;
    }
}
