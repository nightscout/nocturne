using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Configurations.Constants;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
///     MyLife sign-in runs on the shared login retry loop. One login attempt is three SOAP calls, so
///     attempts are counted by the GetUser20 call that opens each one.
/// </summary>
public class MyLifeAuthTokenProviderRetryTests
{
    [Fact]
    public async Task GetValidTokenAsync_RetriesTransportFailure_AndSucceedsOnSecondAttempt()
    {
        var handler = new SoapHandler
        {
            FailFirstUserLocationWith = new HttpRequestException("connection reset")
        };

        var token = await AuthenticateAsync(handler);

        token.Should().Be("auth-token-1");
        handler.LoginAttempts.Should().Be(2, "a transport failure is worth exactly one more attempt");
    }

    /// <summary>Unverified: no recorded MyLife answer to a wrong password is known.</summary>
    [Fact]
    public async Task GetValidTokenAsync_DoesNotRetry_WhenMyLifeAnswersLoginWith401_Unverified()
    {
        var handler = new SoapHandler { LoginStatus = HttpStatusCode.Unauthorized };

        var token = await AuthenticateAsync(handler);

        token.Should().BeNull();
        handler.LoginAttempts.Should().Be(1, "a 401 is a rejection, and retrying it risks lockout");
    }

    /// <summary>
    ///     Unverified: that a 200 with a LoginResult without an auth token is how MyLife refuses a
    ///     password is an assumption.
    /// </summary>
    [Fact]
    public async Task GetValidTokenAsync_DoesNotRetry_WhenLoginReturnsNoAuthToken_Unverified()
    {
        var handler = new SoapHandler { LoginResultJson = "{}" };

        var token = await AuthenticateAsync(handler);

        token.Should().BeNull();
        handler.LoginAttempts.Should().Be(1, "a login answered without a token is final");
    }

    [Fact]
    public async Task GetValidTokenAsync_DoesNotRetry_WhenMyLifeAnswersLoginWith403_Unverified()
    {
        var handler = new SoapHandler { LoginStatus = HttpStatusCode.Forbidden };

        var token = await AuthenticateAsync(handler);

        token.Should().BeNull();
        handler.LoginAttempts.Should().Be(1, "a refused request is not transient");
    }

    /// <summary>
    ///     A member-supplied ServiceUrl the SOAP client refuses to send to: no request is made, so
    ///     nothing about a second attempt could differ.
    /// </summary>
    [Fact]
    public async Task GetValidTokenAsync_DoesNotRetry_WhenServiceUrlIsUnusable()
    {
        var handler = new SoapHandler();
        var logger = new ListLogger<MyLifeAuthTokenProvider>();

        var token = await AuthenticateAsync(handler, serviceUrl: "http://insecure.example.com", logger: logger);

        token.Should().BeNull();
        handler.LoginAttempts.Should().Be(1, "an unusable service URL is a config fault, not a transient one");
        logger.Entries.Should().Contain(e => e.Message.Contains("service URL is unusable"));
    }

    /// <summary>
    ///     Only an address the SOAP client refuses is reported as an unusable service URL. Any other
    ///     <see cref="InvalidOperationException"/> is a defect, and is not filed as one.
    /// </summary>
    [Fact]
    public async Task GetValidTokenAsync_DoesNotReportADefectAsAnUnusableServiceUrl()
    {
        var handler = new SoapHandler { FailFirstUserLocationWith = new InvalidOperationException("a bug") };
        var logger = new ListLogger<MyLifeAuthTokenProvider>();

        await AuthenticateAsync(handler, logger: logger);

        logger.Entries.Should().NotContain(e => e.Message.Contains("service URL is unusable"));
    }

    /// <summary>
    ///     The configured MaxRetryAttempts is what the login loop spends.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task GetValidTokenAsync_SpendsExactlyMaxRetryAttempts_OnAPersistentRetryableError(
        int maxRetryAttempts)
    {
        var handler = new SoapHandler { LoginStatus = HttpStatusCode.ServiceUnavailable };

        var token = await AuthenticateAsync(handler, maxRetryAttempts: maxRetryAttempts);

        token.Should().BeNull();
        handler.LoginAttempts.Should().Be(maxRetryAttempts, "the configured attempt budget is what gets spent");
    }

    /// <summary>
    ///     Unverified: a 200 with no auth token is taken as a refusal the tenant can fix, unlike a login
    ///     that failed with a 5xx.
    /// </summary>
    [Fact]
    public async Task SignInFailureReason_WhenLoginReturnsNoAuthToken_SaysMyLifeDidNotAcceptTheSignIn_Unverified()
    {
        var handler = new SoapHandler { LoginResultJson = "{}" };
        using var httpClient = new HttpClient(handler);
        var provider = ProviderFor(httpClient, serviceUrl: "", maxRetryAttempts: 3, out var config);

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().BeNull();
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Fact]
    public async Task SignInFailureReason_WhenLoginFailsWith503_ReportsATemporaryFailure()
    {
        var handler = new SoapHandler { LoginStatus = HttpStatusCode.ServiceUnavailable };
        using var httpClient = new HttpClient(handler);
        var provider = ProviderFor(httpClient, serviceUrl: "", maxRetryAttempts: 2, out var config);

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().BeNull();
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    private const string Two =
        """[{"OnlinePatientId":"p1","EmailNewPatient":"one@example.com"},{"OnlinePatientId":"p2","EmailNewPatient":"two@example.com"}]""";

    private const string TwoTheOtherWay =
        """[{"OnlinePatientId":"p2","EmailNewPatient":"two@example.com"},{"OnlinePatientId":"p1","EmailNewPatient":"one@example.com"}]""";

    /// <summary>mylife can send the people in any order, so none of them may be taken for being first.</summary>
    [Theory]
    [InlineData(Two, "")]
    [InlineData(TwoTheOtherWay, "")]
    [InlineData(Two, " ")]
    [InlineData(Two, "p3")]
    [InlineData("""[{"OnlinePatientId":"p1"}]""", "p3")]
    [InlineData("""[{"OnlinePatientId":"p1","EmailNewPatient":"same@example.com"},{"OnlinePatientId":"p2","EmailNewPatient":"same@example.com"}]""", "same@example.com")]
    public async Task ASettingThatDoesNotNameOnePerson_SignsInOnceAndAsksForThePatientId(string patients, string patientId)
    {
        var handler = new SoapHandler { PatientsJson = patients };
        using var httpClient = new HttpClient(handler);
        var sessions = new MyLifeSessionCache();
        var tenant = ResolvedTenant.Accessor();
        var provider = ProviderFor(httpClient, serviceUrl: "", maxRetryAttempts: 3, out var config, sessions: sessions, tenant: tenant);
        config.PatientId = patientId;

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().BeNull();
        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.MyLifePatientUnknown);
        handler.LoginAttempts.Should().Be(1);
        sessions.Get(tenant.TenantId).Should().BeNull("a sync reads the person the session names");
    }

    /// <summary>No patient ID that a person can set helps here.</summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"EmailNewPatient":"invited@example.com"}]""")]
    public async Task AListThatNamesNobody_DoesNotAskForThePatientId(string patients)
    {
        using var httpClient = new HttpClient(new SoapHandler { PatientsJson = patients });
        var provider = ProviderFor(httpClient, serviceUrl: "", maxRetryAttempts: 3, out var config);

        (await provider.GetValidTokenAsync(config, CancellationToken.None)).Should().BeNull();

        provider.SignInFailureReason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Theory]
    [InlineData("""[{"OnlinePatientId":"p1"}]""", "", "p1")]
    [InlineData("""[null,{"OnlinePatientId":"p1"}]""", "", "p1")]
    [InlineData("""[{"OnlinePatientId":"p1"},{"OnlinePatientId":"p1"}]""", "", "p1")]
    [InlineData("""[{"EmailNewPatient":"invited@example.com"},{"OnlinePatientId":"p1"}]""", "", "p1")]
    [InlineData("""[{"OnlinePatientId":"p1"},{"OnlinePatientId":"p1","EmailNewPatient":"one@example.com"}]""", "one@example.com", "p1")]
    [InlineData(Two, "p2", "p2")]
    [InlineData(TwoTheOtherWay, "p1", "p1")]
    [InlineData(Two, "TWO@example.com", "p2")]
    [InlineData(Two, " p2 ", "p2")]
    public async Task OnePerson_IsTheOneWhoseDataIsRead(string patients, string patientId, string expected)
    {
        using var httpClient = new HttpClient(new SoapHandler { PatientsJson = patients });
        var sessions = new MyLifeSessionCache();
        var tenant = ResolvedTenant.Accessor();
        var provider = ProviderFor(httpClient, serviceUrl: "", maxRetryAttempts: 3, out var config, sessions: sessions, tenant: tenant);
        config.PatientId = patientId;

        (await provider.GetValidTokenAsync(config, CancellationToken.None)).Should().Be("auth-token-1");

        sessions.Get(tenant.TenantId)!.PatientId.Should().Be(expected);
    }

    private static async Task<string?> AuthenticateAsync(
        SoapHandler handler, string serviceUrl = "", int maxRetryAttempts = 3,
        ILogger<MyLifeAuthTokenProvider>? logger = null)
    {
        using var httpClient = new HttpClient(handler);
        var provider = ProviderFor(httpClient, serviceUrl, maxRetryAttempts, out var config, logger);

        return await provider.GetValidTokenAsync(config, CancellationToken.None);
    }

    private static MyLifeAuthTokenProvider ProviderFor(
        HttpClient httpClient, string serviceUrl, int maxRetryAttempts, out MyLifeConnectorConfiguration config,
        ILogger<MyLifeAuthTokenProvider>? logger = null, IMyLifeSessionCache? sessions = null,
        ITenantAccessor? tenant = null)
    {
        var tenantAccessor = tenant ?? ResolvedTenant.Accessor();

        var retryDelay = new Mock<IRetryDelayStrategy>();
        retryDelay.Setup(r => r.ApplyRetryDelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        config = new MyLifeConnectorConfiguration
        {
            Username = "someone@example.com",
            Password = "hunter2",
            ServiceUrl = serviceUrl,
            MaxRetryAttempts = maxRetryAttempts
        };

        return new MyLifeAuthTokenProvider(
            httpClient,
            new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<MyLifeConnectorConfiguration>(null, null, null),
            tenantAccessor,
            new MyLifeSoapClient(httpClient, NullLogger<MyLifeSoapClient>.Instance),
            sessions ?? new MyLifeSessionCache(),
            logger ?? NullLogger<MyLifeAuthTokenProvider>.Instance,
            retryDelay.Object, timeProvider: TimeProvider.System);
    }

    /// <summary>A sign-in that ends after the settings are saved leaves a session of the old patient in the cache.</summary>
    [Fact]
    public async Task GetValidTokenAsync_AfterThePatientChanged_SignsInForTheNewOne()
    {
        var sessions = new MyLifeSessionCache();
        var tenant = ResolvedTenant.Accessor();
        var handler = new SoapHandler { PatientsJson = Two };
        using var httpClient = new HttpClient(handler);
        var provider = ProviderFor(httpClient, string.Empty, 3, out var config, sessions: sessions, tenant: tenant);
        config.PatientId = "p1";
        await provider.GetValidTokenAsync(config, CancellationToken.None);
        await provider.GetValidTokenAsync(config, CancellationToken.None);
        handler.LoginAttempts.Should().Be(1);
        config.PatientId = "p2";

        await provider.GetValidTokenAsync(config, CancellationToken.None);

        sessions.Get(tenant.TenantId)!.PatientId.Should().Be("p2");
    }

    /// <summary>Answers the three SOAP calls of a MyLife login, with per-test failure injection.</summary>
    private sealed class SoapHandler : HttpMessageHandler
    {
        private const string ServiceUrl = "https://svc.mylife-software.net";

        public Exception? FailFirstUserLocationWith { get; init; }
        public HttpStatusCode LoginStatus { get; init; } = HttpStatusCode.OK;
        public string LoginResultJson { get; init; } = "{\"AuthToken\":\"auth-token-1\",\"UserId\":\"u1\"}";

        public string PatientsJson { get; init; } = "[{\"OnlinePatientId\":\"p1\"}]";

        /// <summary>Each login attempt opens with a GetUser20 call, so these count attempts.</summary>
        public int LoginAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var action = request.Headers.TryGetValues("SOAPAction", out var values)
                ? values.FirstOrDefault()
                : null;

            if (action == MyLifeConstants.SoapActions.GetUser20)
            {
                LoginAttempts++;
                if (FailFirstUserLocationWith != null && LoginAttempts == 1)
                    throw FailFirstUserLocationWith;

                return Task.FromResult(Envelope(
                    HttpStatusCode.OK,
                    "GetUser20Result",
                    $"{{\"Country20\":{{\"ServiceUrl\":\"{ServiceUrl}\"}}}}"));
            }

            if (action == MyLifeConstants.SoapActions.Login)
                return Task.FromResult(LoginStatus == HttpStatusCode.OK
                    ? Envelope(HttpStatusCode.OK, "LoginResult", LoginResultJson)
                    : new HttpResponseMessage(LoginStatus) { Content = new StringContent(string.Empty) });

            if (action == MyLifeConstants.SoapActions.SyncPatientList)
                return Task.FromResult(Envelope(
                    HttpStatusCode.OK, "SyncPatientListResult", PatientsJson));

            throw new InvalidOperationException($"Unexpected SOAP action: {action}");
        }

        private static HttpResponseMessage Envelope(HttpStatusCode status, string element, string payload)
        {
            var xml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
                "<s:Body>" +
                $"<{element}>{System.Security.SecurityElement.Escape(payload)}</{element}>" +
                "</s:Body>" +
                "</s:Envelope>";

            return new HttpResponseMessage(status) { Content = new StringContent(xml) };
        }
    }
}
