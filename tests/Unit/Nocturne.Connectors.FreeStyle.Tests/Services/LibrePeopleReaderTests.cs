using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

/// <summary>
/// The list of followed people, read through the installed registrations so that the client, its headers
/// and its handlers are those of production.
/// </summary>
public class LibrePeopleReaderTests
{
    private const string Follows =
        """
        {"status":0,"data":[
          {"patientId":"patient-1","firstName":"Ada","lastName":"One"},
          {"patientId":"patient-2","firstName":" ","lastName":null},
          null,
          {"patientId":" ","firstName":"No","lastName":"Id"},
          {"firstName":"No","lastName":"Property"},
          {"patientId":"PATIENT-1","firstName":"Ada","lastName":"Again"},
          {"patientId":"patient-3","lastName":"Three"}]}
        """;

    private const string Stored = """{"username":"stored@example.com","region":"EU","patientId":"patient-1"}""";

    private readonly FakeHttpHandler _libre = new();
    private readonly Mock<IConnectorConfigurationService> _store = new(MockBehavior.Strict);
    private readonly Mock<IConnectorTokenCache> _sessions = new(MockBehavior.Strict);
    private readonly Mock<ILogger> _logger = new();

    public LibrePeopleReaderTests()
    {
        _store.Setup(s => s.LeavesOutInstanceSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _libre.On(LibreLinkUpConstants.ApiPaths.Login, FakeHttpHandler.Json(SignedIn));
        _libre.On(LibreLinkUpConstants.ApiPaths.Connections, request =>
            request.Headers.Authorization?.Parameter == Token
            && request.Headers.GetValues("Account-Id").Single() == HashUtils.Sha256Hex("account")
            && request.Headers.Contains("Product")
                ? FakeHttpHandler.Json(Follows)
                : FakeHttpHandler.Status(HttpStatusCode.Unauthorized));
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
    }

    /// <summary>An unsigned JWT that names the account "account".</summary>
    private static readonly string Token = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(
        new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            claims: [new System.Security.Claims.Claim("id", "account")]));

    private static readonly string SignedIn =
        JsonSerializer.Serialize(new { status = 0, data = new { authTicket = new { token = Token } } });

    [Fact]
    public async Task ReadAsync_ATypedPassword_ListsThePeopleWhoCanBeChosen()
    {
        var result = await ReadAsync("""{"username":"typed@example.com","region":"US"}""", new() { ["password"] = "typed" });

        result.Supported.Should().BeTrue();
        result.Reason.Should().BeNull();
        result.People!.Select(p => (p.Id, p.Name)).Should().Equal(
            ("patient-1", "Ada One"), ("patient-2", null), ("patient-3", "Three"));
        result.People!.Select(p => string.Join(',', p.OtherNames)).Should().Equal("Ada One", "", "Three");
        _libre.Requests.Should().OnlyContain(r => r.Uri!.Host == LibreLinkUpConstants.ServerOf("US"));
        _libre.Requests[0].Body.Should().Contain("typed@example.com").And.Contain("\"typed\"");
    }

    [Fact]
    public async Task ReadAsync_NoNameReachesTheLog()
    {
        await ReadAsync("""{"username":"typed@example.com"}""", new() { ["password"] = "typed" });

        var lines = _logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => LoggedState.Text(i.Arguments[2])).ToList();
        lines.Should().NotBeEmpty();
        lines.Should().NotContain(line => line.Contains("Ada") || line.Contains("Three") || line.Contains("patient-1"));
    }

    /// <summary>
    /// The person in the form is the one about to be chosen, and other unsaved settings have no part in the
    /// sign-in, so neither asks for the password again.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheSavedPassword_SignsInWithTheSavedAccount()
    {
        SetUpStored();

        var result = await ReadAsync(
            """{"username":"stored@example.com","region":"EU","patientId":"patient-9","syncGlucose":false}""",
            [], ["password"]);

        result.People.Should().HaveCount(3);
        _libre.Requests[0].Body.Should().Contain("stored@example.com").And.Contain("stored-password");
        _libre.Requests.Should().OnlyContain(r => r.Uri!.Host == LibreLinkUpConstants.ServerOf("EU"));
    }

    [Theory]
    [InlineData("""{"username":"other@example.com","region":"EU"}""")]
    [InlineData("""{"username":"stored@example.com","region":"US"}""")]
    public async Task ReadAsync_TheSavedPasswordForAnotherSignIn_IsNotSent(string configuration)
    {
        SetUpStored();

        var result = await ReadAsync(configuration, [], ["password"]);

        result.SignInNeeded.Should().BeTrue();
        result.People.Should().BeNull();
        _libre.Requests.Should().BeEmpty();
        _store.Verify(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReadAsync_NoPassword_AsksForIt()
    {
        var result = await ReadAsync("""{"username":"typed@example.com"}""", []);

        result.SignInNeeded.Should().BeTrue();
        _libre.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadAsync_ARefusedPassword_IsSentOnceAndNamed()
    {
        var refusing = new FakeHttpHandler().On(
            LibreLinkUpConstants.ApiPaths.Login, FakeHttpHandler.Json("""{"status":2,"error":{"message":"notAuthenticated"}}"""));

        var result = await ReadAsync("""{"username":"typed@example.com"}""", new() { ["password"] = "wrong" }, handler: refusing);

        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
        result.People.Should().BeNull();
        refusing.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ReadAsync_ASignInThatIsNotAnswered_IsNotRepeatedWhateverTheFormSays()
    {
        var down = new FakeHttpHandler().On(
            LibreLinkUpConstants.ApiPaths.Login, FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable));

        var result = await ReadAsync(
            """{"username":"typed@example.com","maxRetryAttempts":5}""", new() { ["password"] = "typed" }, handler: down);

        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        down.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":0}""", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, """{"status":0,"data":null}""", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.OK, "<html>", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(HttpStatusCode.Forbidden, "", ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", ConnectorSyncReason.SourceUnavailable)]
    [InlineData(HttpStatusCode.NotFound, "", ConnectorSyncReason.FetchFailed)]
    public async Task ReadAsync_NoListFromLibreLinkUp_IsAFailureAndNotAnEmptyList(
        HttpStatusCode status, string body, ConnectorSyncReason reason)
    {
        var failing = new FakeHttpHandler()
            .On(LibreLinkUpConstants.ApiPaths.Login, FakeHttpHandler.Json(SignedIn))
            .On(LibreLinkUpConstants.ApiPaths.Connections, FakeHttpHandler.Status(status, body));

        var result = await ReadAsync("""{"username":"typed@example.com"}""", new() { ["password"] = "typed" }, handler: failing);

        result.People.Should().BeNull();
        result.Reason.Should().Be(reason);
        failing.CallsTo(LibreLinkUpConstants.ApiPaths.Connections).Should().Be(1);
    }

    private void SetUpStored()
    {
        _store.Setup(s => s.GetConfigurationAsync("LibreLinkUp", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "LibreLinkUp",
                Configuration = JsonDocument.Parse(Stored),
            });
        _store.Setup(s => s.GetSecretsAsync("LibreLinkUp", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["password"] = "stored-password" });
    }

    /// <summary>
    /// The strict store and session cache fail a read that saves anything, or that touches the session the
    /// syncs share.
    /// </summary>
    private async Task<ConnectorPeopleResult> ReadAsync(
        string configuration, Dictionary<string, string> secrets, string[]? storedSecrets = null, FakeHttpHandler? handler = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new OneLogger(_logger.Object));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(Mock.Of<IRetryDelayStrategy>());
        services.AddSingleton(_sessions.Object);
        services.AddSingleton<ITenantAccessor>(ResolvedTenant.Accessor());
        services.AddKeyedSingleton(ConnectorServiceKeys.Configuration, _store.Object);
        new FreeStyleConnectorInstaller().Install(services, new ConfigurationBuilder().Build());
        // The link-local guard resolves the real host names; the fake answers in its place.
        services.AddHttpClient(CredentialVerificationTokenProvider<LibreLinkAuthTokenProvider>.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler ?? _libre)
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) =>
                handlers.Remove(handlers.Single(h => h is LinkLocalGuardHandler)));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetServices<IConnectorPeopleReader>().Should().ContainSingle().Subject;
        reader.ConnectorId.Should().Be("librelinkup");
        return await reader.ReadAsync(JsonDocument.Parse(configuration), secrets, storedSecrets ?? [], CancellationToken.None);
    }

    private sealed class OneLogger(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
