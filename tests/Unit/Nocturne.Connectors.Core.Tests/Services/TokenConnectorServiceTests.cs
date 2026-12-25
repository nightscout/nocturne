using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// The sign-in step every token connector runs before its sync, and the re-authentication the sync
/// hands its retry loop on a 401.
/// </summary>
public class TokenConnectorServiceTests
{
    [Fact]
    public async Task Sync_SignInRefused_FailsWithTheProvidersReasonAndNeverRunsTheSync()
    {
        var provider = new ScriptedTokenProvider(refuse: true, tokens: [null]);
        var service = new ProbeService(provider);

        var result = await service.RunAsync();

        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        service.SyncRan.Should().BeFalse();
    }

    [Fact]
    public async Task Sync_EmptyToken_IsAFailedSignInAndNeverRunsTheSync()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: [""]);
        var service = new ProbeService(provider);

        var result = await service.RunAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        service.SyncRan.Should().BeFalse();
    }

    [Fact]
    public async Task Sync_SignInSucceeds_HandsTheSyncTheTokenAfterOneSignIn()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["token-1"]);
        var service = new ProbeService(provider);

        var result = await service.RunAsync();

        result.Success.Should().BeTrue();
        service.Failed().Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        service.TokenSeen.Should().Be("token-1");
        provider.Acquired.Should().Be(1);
    }

    [Fact]
    public async Task Sync_PreparesBeforeTheSignIn()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["token-1"]);
        var service = new ProbeService(provider);

        await service.RunAsync();

        service.AcquiredWhenPrepared.Should().Be(0);
    }

    [Fact]
    public async Task Sync_NoSignInNeeded_SkipsPrepareAndSignInAndRunsTheSync()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: []);
        var service = new ProbeService(provider) { SignIn = false };

        var result = await service.RunAsync();

        result.Success.Should().BeTrue();
        service.SyncRan.Should().BeTrue();
        service.AcquiredWhenPrepared.Should().BeNull();
        provider.Acquired.Should().Be(0);
    }

    [Fact]
    public async Task Session_NoSignInNeeded_RefusesToYieldATokenOrSignInAgain()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: []);
        var service = new ProbeService(provider) { SignIn = false };

        await service.RunAsync();

        var token = () => service.Session!.Token;
        var reauthenticate = () => service.Session!.ReauthenticateAsync();
        token.Should().Throw<InvalidOperationException>();
        await reauthenticate.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Reauthenticate_DropsTheRefusedTokenAndHandsTheSyncANewOne()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["old-token", "new-token"]);
        var service = new ProbeService(provider);
        await service.RunAsync();

        var reauthenticated = await service.Session!.ReauthenticateAsync();

        reauthenticated.Should().BeTrue();
        service.Session.Token.Should().Be("new-token");
        provider.Acquired.Should().Be(2, "the cached token the source refused must not be served again");
    }

    [Fact]
    public async Task ARepeatedSignInIsStoredToo()
    {
        var secrets = new ConnectorSecretStore(new());
        var service = new ProbeService(new ScriptedTokenProvider(refuse: false, tokens: ["first", "second"]), secrets: secrets);
        await service.RunAsync();

        await service.Session!.ReauthenticateAsync();

        secrets.Current.Should().Contain("refreshToken", "refresh-of-second");
    }

    [Fact]
    public async Task SecretsSavedDuringTheSignIn_KeepTheirPlace_AndTheNextRunSignsInWithThem()
    {
        var secrets = new ConnectorSecretStore(new() { ["password"] = "old" });
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["old-account", "never-asked-for"]);
        var service = new ProbeService(provider, secrets: secrets);
        secrets.OnRuntimeSave = _ => secrets.Current = new() { ["password"] = "new" };

        var result = await service.RunAsync();

        result.Success.Should().BeTrue();
        service.TokenSeen.Should().Be("old-account", "the run goes on with the token it holds");
        secrets.Current.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "new" });
        (await provider.GetCachedSessionAsync()).Should().BeNull();
        (await service.Session!.ReauthenticateAsync()).Should().BeFalse();
        provider.Acquired.Should().Be(1, "this run's credentials are no longer the stored ones");
        service.Failed().Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>
    /// The sign-in cached its session after a save, and the run ended before it could compare what is stored.
    /// </summary>
    [Fact]
    public async Task ASessionOfSecretsReplacedUnseen_IsNotUsedNorStoredByTheNextRun()
    {
        var secrets = new ConnectorSecretStore(new() { ["password"] = "old" });
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["old-account", "new-account"]);
        secrets.Down();
        await new ProbeService(provider, secrets: secrets).RunAsync();
        secrets.OnRuntimeSave = null;
        secrets.Current = new() { ["password"] = "new", ["refreshToken"] = "pasted" };

        var next = new ProbeService(provider, secrets: secrets);
        await next.RunAsync();

        next.TokenSeen.Should().Be("new-account");
        secrets.Current.Should().Contain("refreshToken", "refresh-of-new-account");
    }

    [Fact]
    public async Task ATokenThatCouldNotBeStored_IsStoredByTheNextRunWithoutASecondSignIn()
    {
        var secrets = new ConnectorSecretStore(new() { ["password"] = "same" });
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["first"]);
        secrets.Down();
        await new ProbeService(provider, secrets: secrets).RunAsync();
        secrets.OnRuntimeSave = null;

        await new ProbeService(provider, secrets: secrets).RunAsync();
        await new ProbeService(provider, secrets: secrets).RunAsync();

        secrets.Current.Should().Contain("refreshToken", "refresh-of-first");
        provider.Acquired.Should().Be(1);
    }

    [Theory]
    [InlineData("before@example.com", 1)]
    [InlineData("after@example.com", 2)]
    public async Task ASessionOfAnotherUsername_IsNotUsed(string username, int signIns)
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["first", "second"]);
        await provider.GetValidTokenAsync(new TestConnectorConfig { Username = "before@example.com" });

        await provider.GetValidTokenAsync(new TestConnectorConfig { Username = username });

        provider.Acquired.Should().Be(signIns);
    }

    [Fact]
    public async Task SecretsSavedBeforeARepeatedSignIn_LeaveNoSessionOfTheOldOnes()
    {
        var secrets = new ConnectorSecretStore(new() { ["password"] = "old" });
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["first", "second"]);
        var service = new ProbeService(provider, secrets: secrets);
        await service.RunAsync();
        secrets.Current = new() { ["password"] = "new" };

        (await service.Session!.ReauthenticateAsync()).Should().BeTrue();

        secrets.Current.Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "new" });
        (await provider.GetCachedSessionAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Reauthenticate_SignInFails_KeepsTheOldTokenAndRecordsTheReason()
    {
        var provider = new ScriptedTokenProvider(refuse: true, tokens: ["old-token", null]);
        var service = new ProbeService(provider);
        await service.RunAsync();

        var reauthenticated = await service.Session!.ReauthenticateAsync();

        reauthenticated.Should().BeFalse();
        service.Session.Token.Should().Be("old-token");
        provider.Acquired.Should().Be(2);
        service.Failed().Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
    }

    [Fact]
    public async Task Reauthenticate_AfterARefusedSignIn_DoesNotSendTheCredentialsAgain()
    {
        var provider = new ScriptedTokenProvider(
            refuse: true, tokens: ["old-token", null, "never-asked-for"], ConnectorSyncReason.SignInCredentialsRefused);
        var service = new ProbeService(provider);
        await service.RunAsync();

        (await service.Session!.ReauthenticateAsync()).Should().BeFalse();
        (await service.Session!.ReauthenticateAsync()).Should().BeFalse();

        provider.Acquired.Should().Be(2, "the run's next request meets the same refusal");
        service.Failed().Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Fact]
    public async Task Reauthenticate_FromTwoRequestsAtOnce_SendsRefusedCredentialsOnce()
    {
        var answer = new TaskCompletionSource();
        var provider = new ScriptedTokenProvider(
            refuse: true, tokens: ["old-token", null, null], ConnectorSyncReason.SignInCredentialsRefused);
        var service = new ProbeService(provider);
        await service.RunAsync();
        provider.Answers = answer.Task;

        var both = Task.WhenAll(service.Session!.ReauthenticateAsync(), service.Session!.ReauthenticateAsync());
        answer.SetResult();

        (await both).Should().Equal(false, false);
        provider.Acquired.Should().Be(2);
    }

    [Fact]
    public async Task Reauthenticate_AfterASignInTheSourceDidNotJudge_SignsInAgain()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["old-token", null, "new-token"]);
        var service = new ProbeService(provider);
        await service.RunAsync();

        (await service.Session!.ReauthenticateAsync()).Should().BeFalse();
        (await service.Session!.ReauthenticateAsync()).Should().BeTrue();

        service.Session.Token.Should().Be("new-token");
    }

    [Fact]
    public async Task ScheduledSync_GlucosePointThatCannotBeRead_FailsBeforeThePrepareAndTheSignIn()
    {
        var provider = new ScriptedTokenProvider(refuse: false, tokens: ["token-1"]);
        var service = new ProbeService(provider, GlucoseReadThat(fails: true).Object) { ResumesFromGlucose = true };

        var result = await service.RunScheduledAsync();

        result.Success.Should().BeFalse();
        service.AcquiredWhenPrepared.Should().BeNull();
        provider.Acquired.Should().Be(0);
        service.SyncRan.Should().BeFalse();
    }

    [Fact]
    public async Task Sync_NoSignInNeeded_ReadsNoResumePoint()
    {
        var publisher = GlucoseReadThat(fails: false);
        var service = new ProbeService(new ScriptedTokenProvider(refuse: false, tokens: []), publisher.Object)
        {
            SignIn = false,
            ResumesFromGlucose = true,
        };

        var result = await service.RunScheduledAsync();

        result.Success.Should().BeTrue();
        publisher.Verify(p => p.Glucose.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Mock<IConnectorPublisher> GlucoseReadThat(bool fails)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        var read = publisher.Setup(p => p.Glucose.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
        if (fails)
            read.ThrowsAsync(new HttpRequestException("watermark store down"));
        else
            read.ReturnsAsync(DateTime.UtcNow);
        return publisher;
    }

    /// <summary>Runs the base's gate over a sync that records what it was handed.</summary>
    private sealed class ProbeService(
        ScriptedTokenProvider provider, IConnectorPublisher? publisher = null, ConnectorSecretStore? secrets = null)
        : TokenConnectorService<TestConnectorConfig, ScriptedTokenProvider>(
            new HttpClient(),
            new ConnectorServerResolver<TestConnectorConfig>(null, null, null),
            NullLogger<ProbeService>.Instance,
            new RecordingRetryDelayStrategy(),
            provider,
            TimeProvider.System,
            publisher)
    {
        private readonly TestConnectorConfig _config = secrets?.ReadInto(new TestConnectorConfig()) ?? new();

        public bool SignIn { get; init; } = true;
        public bool ResumesFromGlucose { get; init; }
        public bool SyncRan { get; private set; }
        public string? TokenSeen { get; private set; }
        public int? AcquiredWhenPrepared { get; private set; }
        public TokenSession? Session { get; private set; }

        protected override string ConnectorSource => "probe";
        public override string ServiceName => "Probe";

        public Task<SyncResult> RunAsync() => SyncDataAsync(new SyncRequest(), _config, CancellationToken.None);

        public Task<SyncResult> RunScheduledAsync() => SyncDataAsync(_config, CancellationToken.None);

        public SyncResult Failed() => AuthenticationFailedResult();

        protected override bool NeedsSignIn(SyncRequest request, TestConnectorConfig config) => SignIn;

        protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TestConnectorConfig config) =>
            ResumesFromGlucose ? [ResumeFamily.Glucose] : [];

        protected override Task PrepareSignInAsync(TestConnectorConfig config, CancellationToken cancellationToken)
        {
            AcquiredWhenPrepared = provider.Acquired;
            return Task.CompletedTask;
        }

        protected override async Task StoreSignInAsync(TestConnectorConfig config, CancellationToken cancellationToken)
        {
            if (secrets is null)
                return;

            var token = (await TokenProvider.GetCachedSessionAsync())!.Token;
            await secrets.Service.TryPersistSecretsAsync(
                config, new Dictionary<string, string?> { ["refreshToken"] = $"refresh-of-{token}" },
                NullLogger.Instance, cancellationToken);
        }

        protected override Task<SyncResult> SyncWithTokenAsync(
            SyncRequest request, TestConnectorConfig config, TokenSession session, CancellationToken cancellationToken)
        {
            SyncRan = true;
            Session = session;
            if (SignIn)
                TokenSeen = session.Token;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    /// <summary>Hands out <paramref name="tokens"/> in order, one per acquisition.</summary>
    private sealed class ScriptedTokenProvider(
        bool refuse, string?[] tokens, ConnectorSyncReason refusal = ConnectorSyncReason.SignInReconnectRequired)
        : AuthTokenProviderBase<TestConnectorConfig>(
            new HttpClient(),
            new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<TestConnectorConfig>(null, null, null),
            ResolvedTenant.Accessor(),
            NullLogger<ScriptedTokenProvider>.Instance,
            new RecordingRetryDelayStrategy())
    {
        public int Acquired { get; private set; }

        protected override string ConnectorName => "Scripted";

        /// <summary>When the source answers; at once unless a test holds it.</summary>
        public Task Answers { get; set; } = Task.CompletedTask;

        protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            var token = tokens[Acquired++];
            await Answers;
            if (token is null && refuse)
                RecordSignInRefused(refusal);

            return (token, DateTime.UtcNow.AddHours(1), null);
        }

    }
}
