using Nocturne.Connectors.Core.Extensions;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// A CareLink sign-in changes the site only once the person confirms the account it belongs to.
/// Driven from start to confirm against a fake CareLink and a stored connector.
/// </summary>
public sealed partial class CareLinkConnectControllerTests
{
    private const string OldConfiguration =
        """{"server":"EU","username":"old-account","countryCode":"gb","syncIntervalMinutes":5}""";

    private readonly TestClock _clock = new();
    private readonly FakeCareLink _careLink = new();
    private readonly StoredConnector _stored = new();
    private MemoryCache? _cache;

    private SignInController SignIn(TenantContext? tenant = null)
    {
        var controller = new SignInController(
            _stored.Service.Object,
            _cache ??= new MemoryCache(new MemoryCacheOptions { Clock = _clock }),
            new SettableTenantAccessor(tenant ?? Tenant()),
            _careLink);
        var httpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: false) };
        var auth = Auth();
        auth.AuthType = AuthType.SessionCookie;
        httpContext.Items["AuthContext"] = auth;
        httpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.ConnectorsReadWrite };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private async Task<(string State, CareLinkConnectCompleteResponse Account)> SignedInAsync(string server = "US")
    {
        var start = Value(await SignIn().Start(new CareLinkConnectStartRequest { Server = server }, default));
        var complete = Value(await SignIn().Complete(
            new CareLinkConnectCompleteRequest { Code = "the-code", State = start.State }, default));
        return (start.State, complete);
    }

    private static CareLinkConnectConfirmRequest Yes(string state, string? typed = null) =>
        new() { State = state, UseAccount = true, Username = typed };

    private static T Value<T>(ActionResult<T> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<T>().Subject;

    [Fact]
    public async Task Complete_names_the_account_and_stores_nothing()
    {
        _stored.Holds(OldConfiguration, "old-token");

        var (_, account) = await SignedInAsync();

        account.Success.Should().BeFalse("an older client reads only this, and nothing is stored");
        account.ConfirmationRequired.Should().BeTrue();
        account.Username.Should().Be("new-account");
        account.Country.Should().Be("US");
        _stored.ShouldHold(OldConfiguration, "old-token");
    }

    /// <summary>CareLink takes the code once, so the sign-in goes on although the client is gone.</summary>
    [Fact]
    public async Task Complete_of_a_client_that_went_away_keeps_the_sign_in_and_trims_the_name()
    {
        _careLink.Profile = (HttpStatusCode.OK, """{"username":" new-account ","country":"US"}""");
        var start = Value(await SignIn().Start(new CareLinkConnectStartRequest(), default));

        var complete = Value(await SignIn().Complete(
            new CareLinkConnectCompleteRequest { Code = "the-code", State = start.State }, new CancellationToken(canceled: true)));

        complete.Username.Should().Be("new-account");
        Value(await SignIn().Confirm(Yes(start.State), default)).Connected.Should().BeTrue();
    }

    [Fact]
    public async Task Complete_gives_no_token_to_the_client()
    {
        var (_, account) = await SignedInAsync();

        JsonSerializer.Serialize(account).Should().NotContain("new-refresh").And.NotContain("new-access");
    }

    [Fact]
    public async Task Confirm_stores_the_tokens_the_region_the_name_and_the_country()
    {
        _stored.Holds(OldConfiguration, "old-token");
        var (state, _) = await SignedInAsync();

        var confirmed = Value(await SignIn().Confirm(Yes(state), default));

        confirmed.Connected.Should().BeTrue();
        confirmed.Username.Should().Be("new-account");
        confirmed.Country.Should().Be("US");
        _stored.Secrets.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["refreshToken"] = "new-refresh",
            ["refreshTokenUsername"] = "new-account",
            ["client_id"] = "the-client",
            ["token_url"] = "https://login.example/oauth/token",
            ["audience"] = "the-audience",
        });
        _stored.ConfigurationShouldBe(
            """{"server":"US","username":"new-account","countryCode":"us","syncIntervalMinutes":5}""");
    }

    [Fact]
    public async Task Confirm_ignores_a_typed_name_when_CareLink_gave_one()
    {
        var (state, _) = await SignedInAsync();

        Value(await SignIn().Confirm(Yes(state, "someone-else"), default)).Username.Should().Be("new-account");

        _stored.StoredUsername.Should().Be("new-account");
    }

    [Fact]
    public async Task No_drops_the_sign_in_and_the_connector_keeps_its_account()
    {
        _stored.Holds(OldConfiguration, "old-token");
        var (state, _) = await SignedInAsync();

        Value(await SignIn().Confirm(new CareLinkConnectConfirmRequest { State = state }, default))
            .Connected.Should().BeFalse();

        (await SignIn().Confirm(Yes(state), default)).Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        _stored.ShouldHold(OldConfiguration, "old-token");
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(11, false)]
    public async Task An_answer_counts_for_ten_minutes(int minutes, bool stored)
    {
        _stored.Holds(OldConfiguration, "old-token");
        var (state, _) = await SignedInAsync();
        _clock.UtcNow += TimeSpan.FromMinutes(minutes);

        var result = (await SignIn().Confirm(Yes(state), default)).Result;

        if (stored)
        {
            result.Should().BeOfType<OkObjectResult>();
            _stored.StoredUsername.Should().Be("new-account");
        }
        else
        {
            result.ShouldBeProblem(StatusCodes.Status400BadRequest);
            _stored.ShouldHold(OldConfiguration, "old-token");
        }
    }

    /// <summary>The first response can be lost, so asking again says what happened and stores nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_answer_after_Yes_reports_the_account_and_stores_nothing(bool useAccount)
    {
        var (state, _) = await SignedInAsync();
        Value(await SignIn().Confirm(Yes(state), default));
        _stored.Holds(OldConfiguration, "old-token");

        var second = Value(await SignIn().Confirm(
            new CareLinkConnectConfirmRequest { State = state, UseAccount = useAccount }, default));

        second.Connected.Should().BeTrue();
        second.Username.Should().Be("new-account");
        _stored.ShouldHold(OldConfiguration, "old-token");
    }

    [Fact]
    public async Task Two_confirmations_at_once_store_the_account_once()
    {
        var (state, _) = await SignedInAsync();
        var saving = new TaskCompletionSource();
        _stored.BeforeSave = () => saving.Task;

        var both = new[] { SignIn().Confirm(Yes(state), default), SignIn().Confirm(Yes(state), default) };
        saving.SetResult();

        foreach (var result in await Task.WhenAll(both).WaitAsync(TimeSpan.FromSeconds(30)))
            Value(result).Connected.Should().BeTrue();
        _stored.Saves.Should().Be(1);
    }

    [Fact]
    public async Task Another_site_cannot_confirm_the_sign_in()
    {
        var (state, _) = await SignedInAsync();
        var other = new TenantContext(Guid.CreateVersion7(), "other", "Other", IsActive: true, IsDemo: false);

        (await SignIn(other).Confirm(Yes(state), default)).Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        Value(await SignIn(other).Confirm(new CareLinkConnectConfirmRequest { State = state }, default));

        _stored.Secrets.Should().BeEmpty();
        Value(await SignIn().Confirm(Yes(state), default)).Connected.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_names_no_sign_in_is_refused(bool useAccount)
    {
        var (state, _) = await SignedInAsync();

        (await SignIn().Confirm(new CareLinkConnectConfirmRequest { State = " ", UseAccount = useAccount }, default))
            .Result.ShouldBeProblem(StatusCodes.Status400BadRequest);

        _stored.Saves.Should().Be(0);
        Value(await SignIn().Confirm(Yes(state), default)).Connected.Should().BeTrue();
    }

    [Fact]
    public async Task A_code_that_was_not_exchanged_yet_cannot_be_confirmed()
    {
        var start = Value(await SignIn().Start(new CareLinkConnectStartRequest(), default));

        (await SignIn().Confirm(Yes(start.State, "typed"), default)).Result
            .ShouldBeProblem(StatusCodes.Status400BadRequest);

        _stored.Secrets.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"username":" "}""")]
    public async Task A_name_that_cannot_be_read_must_be_typed(HttpStatusCode status, string body)
    {
        _stored.Holds(OldConfiguration, "old-token");
        _careLink.Profile = (status, body);

        var (state, account) = await SignedInAsync();
        account.ConfirmationRequired.Should().BeTrue();
        account.Username.Should().BeNull();

        foreach (var missing in new[] { null, "", "  ", new string('a', 257) })
        {
            (await SignIn().Confirm(Yes(state, missing), default)).Result
                .ShouldBeProblem(StatusCodes.Status400BadRequest);
            _stored.ShouldHold(OldConfiguration, "old-token");
        }

        Value(await SignIn().Confirm(Yes(state, " typed-account "), default)).Username.Should().Be("typed-account");
        _stored.StoredUsername.Should().Be("typed-account");
        _stored.Secrets["refreshToken"].Should().Be("new-refresh");
        _stored.Secrets["refreshTokenUsername"].Should().Be("typed-account");
    }

    [Fact]
    public async Task A_save_that_failed_can_be_confirmed_again()
    {
        var (state, _) = await SignedInAsync();
        _stored.BeforeSave = () => throw new InvalidOperationException("database");

        var failing = async () => await SignIn().Confirm(Yes(state), default);
        await failing.Should().ThrowAsync<InvalidOperationException>("the person must not read that it is connected");

        _stored.BeforeSave = null;
        Value(await SignIn().Confirm(Yes(state), default)).Connected.Should().BeTrue();
    }

    [Fact]
    public async Task A_closed_tab_does_not_stop_the_save_halfway()
    {
        var (state, _) = await SignedInAsync();
        using var tab = new CancellationTokenSource();
        _stored.BeforeSave = tab.CancelAsync;

        await SignIn().Confirm(Yes(state), tab.Token);

        _stored.Secrets["refreshToken"].Should().Be("new-refresh");
        _stored.StoredUsername.Should().Be("new-account");
    }

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class SignInController(
        IConnectorConfigurationService configuration, IMemoryCache cache, ITenantAccessor tenant, FakeCareLink careLink)
        : CareLinkConnectController(
            configuration, cache, tenant, Mock.Of<IJwtService>(), NullLoggerFactory.Instance,
            NullLogger<CareLinkConnectController>.Instance)
    {
        protected override CareLinkAuthFlowService CreateAuthFlow() => new(NullLogger.Instance, careLink.Handler());
    }

    /// <summary>Medtronic's discovery, token and profile endpoints.</summary>
    private sealed class FakeCareLink
    {
        public (HttpStatusCode Status, string Body) Profile { get; set; } =
            (HttpStatusCode.OK, """{"username":"new-account","country":"US"}""");

        public HttpMessageHandler Handler() => new Endpoints(this);

        private (HttpStatusCode Status, string Body) Answer(string path) => path switch
        {
            "/sso.json" => (HttpStatusCode.OK,
                """
                {"server":{"hostname":"login.example"},
                 "client":{"client_id":"the-client","scope":"s","audience":"the-audience","redirect_uri":"com.medtronic.carepartner:/sso"},
                 "system_endpoints":{"authorization_endpoint_path":"/authorize","token_endpoint_path":"/oauth/token"}}
                """),
            "/oauth/token" => (HttpStatusCode.OK, """{"access_token":"new-access","refresh_token":"new-refresh"}"""),
            "/patient/users/me" => Profile,
            _ => (HttpStatusCode.OK,
                """{"CP":[{"region":"EU","Auth0SSOConfiguration":"https://c.example/sso.json"},{"region":"US","Auth0SSOConfiguration":"https://c.example/sso.json"}]}"""),
        };

        private sealed class Endpoints(FakeCareLink careLink) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var (status, body) = careLink.Answer(request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
            }
        }
    }

    /// <summary>What the site stores for the connector, behind the service that writes it.</summary>
    private sealed class StoredConnector
    {
        private string? _configuration;

        public StoredConnector()
        {
            Service
                .Setup(s => s.GetConfigurationAsync("carelink", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => _configuration is null
                    ? null
                    : new ConnectorConfigurationResponse { Configuration = JsonDocument.Parse(_configuration) });
            Service
                .Setup(s => s.SaveConfigurationWithSecretsAsync("carelink", It.IsAny<JsonDocument>(),
                    It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, JsonDocument saved, Dictionary<string, string> secrets, string? _, CancellationToken ct) =>
                {
                    Saves++;
                    if (BeforeSave is { } before)
                        await before();
                    ct.ThrowIfCancellationRequested();
                    _configuration = saved.RootElement.GetRawText();
                    Secrets = secrets;
                });
        }

        public Mock<IConnectorConfigurationService> Service { get; } = new(MockBehavior.Strict);

        public Dictionary<string, string> Secrets { get; private set; } = [];

        public int Saves { get; private set; }

        /// <summary>Runs as the save begins.</summary>
        public Func<Task>? BeforeSave { get; set; }

        public string? StoredUsername =>
            _configuration is null ? null : JsonDocument.Parse(_configuration).RootElement.GetProperty("username").GetString();

        public void Holds(string configuration, string refreshToken)
        {
            _configuration = configuration;
            Secrets = new Dictionary<string, string> { ["refresh_token"] = refreshToken };
        }

        public void ShouldHold(string configuration, string refreshToken)
        {
            ConfigurationShouldBe(configuration);
            Secrets.Should().BeEquivalentTo(new Dictionary<string, string> { ["refresh_token"] = refreshToken });
        }

        public void ConfigurationShouldBe(string expected) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(_configuration!)!
                .ToDictionary(p => p.Key, p => p.Value.ToString())
                .Should().BeEquivalentTo(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(expected)!
                    .ToDictionary(p => p.Key, p => p.Value.ToString()));
    }
}
