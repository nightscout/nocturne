using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     Token acquisition runs on the same retry loop as the connector services, so a configured
///     <see cref="Nocturne.Connectors.Core.Models.BaseConnectorConfiguration.MaxRetryAttempts"/>
///     counts total attempts here too, and 0 has to buy one attempt instead of skipping acquisition.
/// </summary>
public class AuthTokenProviderBaseRetryTests
{
    [Fact]
    public async Task ExecuteWithRetryAsync_ZeroMaxRetries_AttemptsExactlyOnce()
    {
        var delays = new RecordingRetryDelayStrategy();
        using var provider = BuildProvider(delays);
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                return Task.FromResult<(string? Result, bool ShouldRetry)>((null, true));
            },
            maxRetries: 0);

        token.Should().BeNull();
        attempts.Should().Be(1, "0 is clamped to a single attempt");
        delays.DelayedAttempts.Should().BeEmpty("a single attempt has nothing to wait between");
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RetryableFailure_AttemptsUpToMaxRetries()
    {
        var delays = new RecordingRetryDelayStrategy();
        using var provider = BuildProvider(delays);
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                return Task.FromResult<(string? Result, bool ShouldRetry)>((null, true));
            },
            maxRetries: 3);

        token.Should().BeNull();
        attempts.Should().Be(3, "maxRetries counts attempts, not retries on top of a first try");
        delays.DelayedAttempts.Should().Equal([0, 1], "three attempts leave two gaps to delay in");
    }

    /// <summary>
    ///     A limit is no word on the credentials, whichever way it ends the sign-in: the run is then paced
    ///     and shown as a limit, not as a sign-in that failed.
    /// </summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    public async Task ExecuteWithRetryAsync_ALimit_IsNamedAsOne(bool endedByThePace, int expectedAttempts)
    {
        using var provider = BuildProvider(new RecordingRetryDelayStrategy());
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                throw endedByThePace
                    ? new SourceFetchException("limited", FetchFailure.Of(HttpStatusCode.TooManyRequests))
                    : new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests);
            },
            maxRetries: 3);

        token.Should().BeNull();
        attempts.Should().Be(expectedAttempts);
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.RateLimited);
    }

    /// <summary>
    ///     A status on the exception is the source's verdict. Sending a rejected credential again
    ///     cannot change the answer and risks vendor-side lockout.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ExecuteWithRetryAsync_HttpFailureCarryingARejection_AttemptsExactlyOnce(
        HttpStatusCode status)
    {
        var delays = new RecordingRetryDelayStrategy();
        using var provider = BuildProvider(delays);
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                throw new HttpRequestException("rejected", null, status);
            },
            maxRetries: 3);

        token.Should().BeNull();
        attempts.Should().Be(1);
        delays.DelayedAttempts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ExecuteWithRetryAsync_HttpFailureCarryingARetryableStatus_AttemptsUpToMaxRetries(
        HttpStatusCode status)
    {
        using var provider = BuildProvider();
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                throw new HttpRequestException("busy", null, status);
            },
            maxRetries: 3);

        token.Should().BeNull();
        attempts.Should().Be(3);
    }

    /// <summary>
    ///     A transport failure carries no status because no answer arrived, and that is exactly the
    ///     failure another attempt can change.
    /// </summary>
    [Fact]
    public async Task ExecuteWithRetryAsync_HttpFailureCarryingNoStatus_AttemptsUpToMaxRetries()
    {
        using var provider = BuildProvider();
        var attempts = 0;

        var token = await provider.InvokeExecuteWithRetryAsync(
            _ =>
            {
                attempts++;
                throw new HttpRequestException("connection reset");
            },
            maxRetries: 3);

        token.Should().BeNull();
        attempts.Should().Be(3);
    }

    /// <summary>
    ///     A run withdrawn mid-backoff is not a failed sign-in. Swallowing the cancellation here
    ///     would return a null token the caller reports as a connector failure, hiding the stop.
    /// </summary>
    [Fact]
    public async Task GetValidTokenAsync_CancelledDuringRetryDelay_PropagatesCancellation()
    {
        var tenantAccessor = ResolvedTenant.Accessor();

        using var cts = new CancellationTokenSource();
        using var provider = new CountingTokenProvider(
            new HttpClient(),
            new ConnectorTokenCache(TimeProvider.System),
            NoOpResolver,
            tenantAccessor,
            NullLogger<CountingTokenProvider>.Instance,
            new CancellingRetryDelayStrategy(cts));

        await FluentActions.Awaiting(() =>
                provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>(
                "a withdrawn run must not be reported as a failed sign-in");
    }

    /// <summary>
    ///     The configured value is what reaches the login loop, so a tenant raising or lowering
    ///     it changes how many times the connector authenticates.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(10, 10)]
    public async Task AcquireToken_AttemptsLoginAsManyTimesAsMaxRetryAttempts(
        int maxRetryAttempts, int expectedAttempts)
    {
        var tenantAccessor = ResolvedTenant.Accessor();

        using var httpClient = new HttpClient();
        using var provider = new CountingTokenProvider(
            httpClient,
            new ConnectorTokenCache(TimeProvider.System),
            NoOpResolver,
            tenantAccessor,
            NullLogger<CountingTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>());

        var token = await provider.GetValidTokenAsync(
            new TestConnectorConfig { MaxRetryAttempts = maxRetryAttempts },
            CancellationToken.None);

        token.Should().BeNull("every login attempt was made to fail");
        provider.LoginCalls.Should().Be(expectedAttempts);
    }

    /// <summary>
    ///     A run that never got a token fetches nothing, which several connectors report as a
    ///     successful sync that found no data. What is recorded here is the only thing that tells the
    ///     tenant the sign-in was the reason.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AcquireToken_RefusedByTheSource_NamesTheCredentials(HttpStatusCode status)
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        using var provider = BuildSignInProvider(cache, tenantId,
            _ => throw new HttpRequestException("rejected", null, status));

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        token.Should().BeNull();
        cache.GetSignInFailure(SignInProvider.Name, tenantId)
            .Should().Be(ConnectorSyncReason.SignInCredentialsRefused, "the tenant can only act on what they entered");
    }

    /// <summary>
    ///     Everything else a source answers is about the source, not the credentials. Telling someone
    ///     to change a working password during an outage costs them their data while they chase a
    ///     fault that is not theirs — 400 is Cognito's throttling answer, 403 is a firewall's, 404 and 405 are routing, and
    ///     a null result with no retry is any vendor body the connector could not use.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AcquireToken_UnusableAnswerFromTheSource_SaysNothingAboutTheCredentials(
        HttpStatusCode status)
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        using var provider = BuildSignInProvider(cache, tenantId,
            _ => throw new HttpRequestException("unusable", null, status));

        await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        cache.GetSignInFailure(SignInProvider.Name, tenantId)
            .Should().Be(ConnectorSyncReason.SignInUnavailable, "the connector still could not sign in, and that has to be visible");
    }

    /// <inheritdoc cref="AcquireToken_UnusableAnswerFromTheSource_SaysNothingAboutTheCredentials"/>
    [Fact]
    public async Task AcquireToken_GivenUpOnByTheProvider_SaysNothingAboutTheCredentials()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        using var provider = BuildSignInProvider(cache, tenantId,
            _ => Task.FromResult<(string? Result, bool ShouldRetry)>((null, false)));

        await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>
    ///     A transient failure must not tell someone their password is wrong, or anything else,
    ///     however many attempts it consumes.
    /// </summary>
    [Fact]
    public async Task AcquireToken_ExhaustedByTransportFailures_RecordsNoSignInFailure()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        using var provider = BuildSignInProvider(cache, tenantId,
            _ => throw new HttpRequestException("connection reset"));

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        token.Should().BeNull();
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().BeNull();
    }

    /// <summary>
    ///     A provider reads whether the attempt's answer refused the credentials to decide what a
    ///     failed attempt means; an outage is not a refusal.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task AttemptRefusedCredentials_IsTrueOnlyForARefusal(HttpStatusCode answer, bool refused)
    {
        using var provider = new RefusalReadingProvider(answer, SettableTenantAccessor.Resolved(Guid.NewGuid()));

        await provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 1 }, CancellationToken.None);

        provider.Refused.Should().Be(refused);
    }

    /// <summary>
    ///     One tenant's refused credentials say nothing about another's, and the two share both the
    ///     cache and the connector name.
    /// </summary>
    [Fact]
    public async Task AcquireToken_RefusedForOneTenant_LeavesAnotherTenantsSignInAlone()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var refused = Guid.NewGuid();
        var unaffected = Guid.NewGuid();

        using var provider = BuildSignInProvider(cache, refused,
            _ => throw new HttpRequestException("rejected", null, HttpStatusCode.Unauthorized));
        await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        cache.GetSignInFailure(SignInProvider.Name, refused).Should().NotBeNull();
        cache.GetSignInFailure(SignInProvider.Name, unaffected).Should().BeNull();
    }

    [Fact]
    public async Task AcquireToken_HeaderValueRefused_IsAttemptedOnceAndNamesTheRefusal()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        var sent = 0;
        using var client = GuardedClient((_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([PublicAddress]), () => sent++);
        var attempts = 0;
        using var provider = BuildSignInProvider(cache, tenantId, async _ =>
        {
            attempts++;
            using var request = new HttpRequestMessage(HttpMethod.Get, SignInUrl);
            request.Headers.TryAddWithoutValidation("X-Session", "token\u0001");
            using var response = await client.SendAsync(request);
            return ("token-1", false);
        });

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }, CancellationToken.None);

        token.Should().BeNull();
        attempts.Should().Be(1);
        sent.Should().Be(0);
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().Be(ConnectorSyncReason.RequestRefused);
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.RequestRefused);
    }

    [Fact]
    public async Task AcquireToken_AddressRefused_IsAttemptedOnceAndNamesTheRefusal()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        var sent = 0;
        using var client = GuardedClient(
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("169.254.169.254")]),
            () => sent++);
        var attempts = 0;
        using var provider = BuildSignInProvider(cache, tenantId, async _ =>
        {
            attempts++;
            using var response = await client.GetAsync(SignInUrl);
            return ("token-1", false);
        });

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }, CancellationToken.None);

        token.Should().BeNull();
        attempts.Should().Be(1);
        sent.Should().Be(0);
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().Be(ConnectorSyncReason.RequestRefused);
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.RequestRefused);
    }

    [Fact]
    public async Task AcquireToken_RedirectWithTheBodyToAnotherOriginRefused_IsAttemptedOnceAndNamesTheRefusal()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        var sent = 0;
        using var client = GuardedClient(
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([PublicAddress]),
            () => sent++,
            redirectTo: "https://elsewhere.example/token");
        var attempts = 0;
        using var provider = BuildSignInProvider(cache, tenantId, async _ =>
        {
            attempts++;
            using var content = new StringContent("grant_type=password");
            using var response = await client.PostAsync(SignInUrl, content);
            return ("token-1", false);
        });

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }, CancellationToken.None);

        token.Should().BeNull();
        attempts.Should().Be(1);
        sent.Should().Be(1);
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().Be(ConnectorSyncReason.RequestRefused);
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.RequestRefused);
    }

    /// <summary>
    ///     A name that does not resolve can resolve a moment later, so the refusal it meets is not
    ///     final and the sign-in tries again.
    /// </summary>
    [Fact]
    public async Task AcquireToken_NameThatDoesNotResolveOnce_IsTriedAgainAndSignsIn()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        var resolves = false;
        var sent = 0;
        using var client = GuardedClient(
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>(resolves ? [PublicAddress] : []),
            () => sent++);
        var attempts = 0;
        using var provider = BuildSignInProvider(cache, tenantId, async attempt =>
        {
            attempts++;
            resolves = attempt > 0;
            using var response = await client.GetAsync(SignInUrl);
            return ("token-1", false);
        });

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }, CancellationToken.None);

        token.Should().Be("token-1");
        attempts.Should().Be(2);
        sent.Should().Be(1);
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().BeNull();
    }

    private const string SignInUrl = "https://sign-in.example/token";

    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.216.34");

    /// <summary>
    ///     The two guards of a connector client, in their order, over a source that answers 200, or
    ///     a <c>307</c> to <paramref name="redirectTo"/>.
    /// </summary>
    private static HttpClient GuardedClient(
        OutboundDestination.AddressResolver resolver, Action sent, string? redirectTo = null) =>
        new(new LinkLocalGuardHandler(NullLogger<LinkLocalGuardHandler>.Instance, resolver)
        {
            InnerHandler = new HeaderValueGuardHandler { InnerHandler = new AnsweringHandler(sent, redirectTo) },
        });

    private sealed class AnsweringHandler(Action sent, string? redirectTo) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent();
            return Task.FromResult(redirectTo is null
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri(redirectTo) } });
        }
    }

    [Fact]
    public async Task AcquireToken_AcceptedAfterARefusal_ClearsTheSignInFailure()
    {
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        cache.SetSignInFailure(SignInProvider.Name, tenantId, ConnectorSyncReason.SignInCredentialsRefused);

        using var provider = BuildSignInProvider(cache, tenantId,
            _ => Task.FromResult<(string? Result, bool ShouldRetry)>(("token-1", false)));

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);

        token.Should().Be("token-1");
        cache.GetSignInFailure(SignInProvider.Name, tenantId).Should().BeNull();
    }

    /// <summary>
    ///     An HttpClient timeout surfaces as a <see cref="TaskCanceledException"/> while the caller's
    ///     token is still live, so a credential check against a slow source has to report that it
    ///     could not verify rather than throw into the settings page that asked.
    /// </summary>
    [Fact]
    public async Task VerifyCredentialsAsync_AcquireTimesOut_SaysTheFailureIsTemporary()
    {
        using var provider = new ThrowingTokenProvider(new TaskCanceledException("timed out"));

        var verified = await provider.VerifyCredentialsAsync(new TestConnectorConfig(), CancellationToken.None);

        verified.Success.Should().BeFalse("a timeout is a failed credential check, not a withdrawn run");
        verified.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task VerifyCredentialsAsync_RefusedByTheSource_GivesTheReasonASyncWould()
    {
        using var provider = BuildSignInProvider(new ConnectorTokenCache(TimeProvider.System), Guid.NewGuid(),
            _ => throw new HttpRequestException("refused", null, HttpStatusCode.Unauthorized));

        var verified = await provider.VerifyCredentialsAsync(new TestConnectorConfig(), CancellationToken.None);

        verified.Success.Should().BeFalse();
        verified.Reason.Should().Be(provider.SignInFailureReason).And.Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Fact]
    public async Task VerifyCredentialsAsync_RunsOutOfAttempts_SaysTheFailureIsTemporary()
    {
        using var provider = BuildSignInProvider(new ConnectorTokenCache(TimeProvider.System), Guid.NewGuid(),
            _ => Task.FromResult<(string? Result, bool ShouldRetry)>((null, true)));

        var verified = await provider.VerifyCredentialsAsync(
            new TestConnectorConfig { MaxRetryAttempts = 2 }, CancellationToken.None);

        verified.Success.Should().BeFalse();
        verified.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task VerifyCredentialsAsync_ARefusalDoesNotLeakIntoTheNextVerification()
    {
        HttpStatusCode? status = HttpStatusCode.Unauthorized;
        using var provider = BuildSignInProvider(new ConnectorTokenCache(TimeProvider.System), Guid.NewGuid(),
            _ => throw new HttpRequestException("failed", null, status));
        var config = new TestConnectorConfig { MaxRetryAttempts = 1 };

        var refused = await provider.VerifyCredentialsAsync(config, CancellationToken.None);
        status = null;
        var unreachable = await provider.VerifyCredentialsAsync(config, CancellationToken.None);

        refused.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
        unreachable.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>
    ///     A request of the sign-in sent outside the shared loop, such as a token refresh, is refused
    ///     the same way inside it, so a final refusal is what the tenant is told. A name that does not
    ///     resolve is not final, and the tenant is told to wait.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcquireToken_RefusalOutsideTheSignInLoop_NamesOnlyAFinalRefusal(bool isFinal)
    {
        const string refusal = "Nocturne did not send a request. The 'X-Session' header of the request has a character that Nocturne cannot send.";
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var tenantId = Guid.NewGuid();
        using var provider = new ThrowingTokenProvider(new OutboundRefusedException(refusal, isFinal), cache, tenantId);

        var token = await provider.GetValidTokenAsync(new TestConnectorConfig(), CancellationToken.None);
        var verified = await provider.VerifyCredentialsAsync(new TestConnectorConfig(), CancellationToken.None);

        token.Should().BeNull();
        cache.GetSignInFailure("Throwing", tenantId).Should().Be(isFinal ? ConnectorSyncReason.RequestRefused : null);
        verified.Success.Should().BeFalse();
        verified.Reason.Should().Be(isFinal ? ConnectorSyncReason.RequestRefused : ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>A caller who cancelled still has to see the cancellation, not a false verdict.</summary>
    [Fact]
    public async Task VerifyCredentialsAsync_CancelledByTheCaller_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var provider = new ThrowingTokenProvider(new OperationCanceledException(cts.Token));

        await FluentActions.Awaiting(() =>
                provider.VerifyCredentialsAsync(new TestConnectorConfig(), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static SignInProvider BuildSignInProvider(
        IConnectorTokenCache cache,
        Guid tenantId,
        Func<int, Task<(string? Result, bool ShouldRetry)>> login)
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(tenantId);

        return new SignInProvider(
            new HttpClient(),
            cache,
            NoOpResolver,
            tenantAccessor,
            NullLogger<SignInProvider>.Instance,
            login);
    }

    /// <summary>Runs one caller-supplied login attempt per try through the shared retry loop.</summary>
    private sealed class SignInProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<TestConnectorConfig> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger logger,
        Func<int, Task<(string? Result, bool ShouldRetry)>> login)
        : AuthTokenProviderBase<TestConnectorConfig>(
            httpClient, tokenCache, serverResolver, tenantAccessor, logger, new RecordingRetryDelayStrategy())
    {
        internal const string Name = "SignIn";

        protected override string ConnectorName => Name;

        protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            var token = await ExecuteWithRetryAsync(
                login,
                LoginAttempts(config),
                "sign-in",
                cancellationToken);

            return (token, DateTime.UtcNow.AddHours(1), null);
        }
    }

    /// <summary>Records <paramref name="answer"/> for its one attempt and reads the verdict back.</summary>
    private sealed class RefusalReadingProvider(HttpStatusCode answer, ITenantAccessor tenantAccessor)
        : AuthTokenProviderBase<TestConnectorConfig>(
            new HttpClient(), new ConnectorTokenCache(TimeProvider.System), NoOpResolver, tenantAccessor,
            NullLogger<RefusalReadingProvider>.Instance, new RecordingRetryDelayStrategy())
    {
        internal bool? Refused { get; private set; }

        protected override string ConnectorName => "RefusalReading";

        protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            var token = await ExecuteWithRetryAsync<string>(
                _ =>
                {
                    RecordLoginAnswer(answer);
                    Refused = AttemptRefusedCredentials;
                    return Task.FromResult<(string? Result, bool ShouldRetry)>((null, false));
                },
                LoginAttempts(config),
                "sign-in",
                cancellationToken);

            return (token, DateTime.UtcNow.AddHours(1), null);
        }
    }

    private static readonly ConnectorServerResolver<TestConnectorConfig> NoOpResolver = new(null, null, null);

    private static RetryTokenProvider BuildProvider(IRetryDelayStrategy? delays = null) => new(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        NoOpResolver,
        new SettableTenantAccessor(),
        NullLogger<RetryTokenProvider>.Instance,
        delays ?? new RecordingRetryDelayStrategy());

    private sealed class RetryTokenProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<TestConnectorConfig> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger logger,
        IRetryDelayStrategy retryDelayStrategy)
        : AuthTokenProviderBase<TestConnectorConfig>(
            httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
    {
        protected override string ConnectorName => "Test";

        // Exposes the protected retry helper so its attempt-count behaviour can be tested directly.
        public Task<string?> InvokeExecuteWithRetryAsync(
            Func<int, Task<(string? Result, bool ShouldRetry)>> operation,
            int maxRetries)
            => ExecuteWithRetryAsync(
                operation,
                maxRetries,
                "test token acquisition",
                CancellationToken.None);

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    /// <summary>Fails every credential check with the supplied exception.</summary>
    private sealed class ThrowingTokenProvider(
        Exception loginFailure, IConnectorTokenCache? cache = null, Guid? tenantId = null)
        : AuthTokenProviderBase<TestConnectorConfig>(
            new HttpClient(),
            cache ?? new ConnectorTokenCache(TimeProvider.System),
            NoOpResolver,
            tenantId is { } tenant ? SettableTenantAccessor.Resolved(tenant) : new SettableTenantAccessor(),
            NullLogger<ThrowingTokenProvider>.Instance,
            new RecordingRetryDelayStrategy())
    {
        protected override string ConnectorName => "Throwing";

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
            => Task.FromException<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>(loginFailure);
    }

    /// <summary>
    ///     A token is refetched <see cref="AuthTokenProviderBase{TConfig}.TokenLifetimeBufferMinutes"/>
    ///     before the source says it expires, so a request never carries a token about to lapse.
    /// </summary>
    [Fact]
    public async Task GetValidTokenAsync_RefetchesFromTheRefreshMargin()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var tenantAccessor = ResolvedTenant.Accessor();
        using var provider = new LifetimeTokenProvider(
            new HttpClient(),
            new ConnectorTokenCache(clock),
            NoOpResolver,
            tenantAccessor,
            NullLogger<LifetimeTokenProvider>.Instance,
            clock,
            TimeSpan.FromMinutes(30));
        var config = new TestConnectorConfig();

        await provider.GetValidTokenAsync(config);
        provider.AcquireCalls.Should().Be(1);

        clock.Advance(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(1));
        await provider.GetValidTokenAsync(config);
        provider.AcquireCalls.Should().Be(1, "one second before the 5 minute margin the cached token still serves");

        clock.Advance(TimeSpan.FromSeconds(1));
        await provider.GetValidTokenAsync(config);
        provider.AcquireCalls.Should().Be(2, "at the margin the token is refetched");

        clock.Advance(TimeSpan.FromMinutes(25) + TimeSpan.FromSeconds(1));
        await provider.GetValidTokenAsync(config);
        provider.AcquireCalls.Should().Be(3, "after the margin the token is refetched");
    }

    /// <summary>Hands out a token living <paramref name="lifetime"/> from the injected clock.</summary>
    private sealed class LifetimeTokenProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<TestConnectorConfig> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger logger,
        TimeProvider clock,
        TimeSpan lifetime)
        : AuthTokenProviderBase<TestConnectorConfig>(
            httpClient, tokenCache, serverResolver, tenantAccessor, logger, new RecordingRetryDelayStrategy())
    {
        internal int AcquireCalls { get; private set; }

        protected override string ConnectorName => "Lifetime";

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            AcquireCalls++;
            return Task.FromResult<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>(
                ($"token-{AcquireCalls}", clock.GetUtcNow().UtcDateTime + lifetime, null));
        }
    }

    /// <summary>Fails every login, recording how many times it was asked to try.</summary>
    private sealed class CountingTokenProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<TestConnectorConfig> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger logger,
        IRetryDelayStrategy retryDelayStrategy)
        : AuthTokenProviderBase<TestConnectorConfig>(
            httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
    {
        internal int LoginCalls { get; private set; }

        protected override string ConnectorName => "Counting";

        protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            var token = await ExecuteWithRetryAsync<string>(
                _ =>
                {
                    LoginCalls++;
                    return Task.FromResult<(string? Result, bool ShouldRetry)>((null, true));
                },
                LoginAttempts(config),
                "counting login",
                cancellationToken);

            return (token, DateTime.UtcNow.AddHours(1), null);
        }
    }

    /// <summary>Cancels the run's token partway through a delay, as a stopping host would.</summary>
    private sealed class CancellingRetryDelayStrategy(CancellationTokenSource cts) : IRetryDelayStrategy
    {
        public Task ApplyRetryDelayAsync(int attemptNumber, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
