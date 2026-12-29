using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

/// <summary>
/// The fake answers as api.tidepool.org does: <c>/data/{userId}</c> refuses a session it no longer
/// honours, and a user id the session may not read, with 403 <c>data_cant_view</c>, never 401.
/// </summary>
public class TidepoolSessionTests
{
    private const string AccountUserId = "f7f335c9f2";
    private const string SharedUserId = "0123456789";

    [Fact]
    public async Task ASessionTidepoolHasDropped_IsReplacedBySigningInOnce()
    {
        var tidepool = new FakeTidepool();
        var (service, config) = Build(tidepool, Config());

        var first = await GlucoseSync(service, config);
        first.Success.Should().BeTrue(string.Join("; ", first.Errors));

        tidepool.DropSessions();

        var second = await GlucoseSync(service, config);

        second.Success.Should().BeTrue(string.Join("; ", second.Errors));
        tidepool.Logins.Should().Be(2, "the first sync signs in, and the refusal on the second signs in once more");
        tidepool.DataPaths.Should().HaveCount(3);
    }

    [Fact]
    public async Task ARefusalOfTheNewSessionToo_IsReportedAsNoAccess_AfterOneMoreSignIn()
    {
        var tidepool = new FakeTidepool { Readable = [] };
        var (service, config) = Build(tidepool, Config());

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should()
            .Contain("Tidepool accepted the sign-in but refused access to the data");
        tidepool.Logins.Should().Be(2, "one sign-in for the run and one for the refusal, and no more");
        tidepool.DataPaths.Should().HaveCount(2);
    }

    /// <summary>The password was changed, so the person is sent to it and not to who may see the data.</summary>
    [Fact]
    public async Task ADroppedSessionWhoseNewSignInIsRefused_IsReportedAsRefusedCredentials()
    {
        var tidepool = new FakeTidepool();
        var (service, config) = Build(tidepool, Config());
        (await GlucoseSync(service, config)).Success.Should().BeTrue();
        tidepool.DropSessions();
        tidepool.RefusesSignIn = true;

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    [Fact]
    public async Task ASignInThatNamesNoUser_IsASignInProblem_AndAsksForNoData()
    {
        var tidepool = new FakeTidepool { LoginBody = "{}" };
        var (service, config) = Build(tidepool, Config());

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        tidepool.DataPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusalOfTheTreatmentFetches_IsReportedAsNoAccess()
    {
        var tidepool = new FakeTidepool { Readable = [] };
        var (service, config) = Build(tidepool, Config());

        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain("refused access to the data");
    }

    [Theory]
    [InlineData("other@example.com")]
    [InlineData("Other Name")]
    [InlineData("0123456789a")]
    public async Task AUserIdSettingThatNamesNobody_ReadsNothingAndSaysSo(string configured)
    {
        var tidepool = new FakeTidepool();
        var (service, config) = Build(tidepool, Config(configured));

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.PatientNotFound);
        tidepool.DataPaths.Should().BeEmpty();
    }

    [Theory]
    [InlineData("person@example.com")]
    [InlineData(" Person@Example.com ")]
    [InlineData("second@example.com")]
    [InlineData("person-name")]
    public async Task AUserIdSettingThatIsAnOwnName_ReadsTheSignedInAccount(string configured)
    {
        var tidepool = new FakeTidepool();
        var (service, config) = Build(tidepool, Config(configured));

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        tidepool.DataPaths.Should().OnlyContain(p => p == $"/data/{AccountUserId}");
    }

    [Fact]
    public async Task ASharedUserIdOfAnotherPerson_IsRead()
    {
        var tidepool = new FakeTidepool { Readable = [AccountUserId, SharedUserId] };
        var (service, config) = Build(tidepool, Config($" {SharedUserId} "));

        var result = await GlucoseSync(service, config);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        tidepool.DataPaths.Should().OnlyContain(p => p == $"/data/{SharedUserId}");
    }

    /// <summary>A sign-in that ends after the settings are saved leaves a session of the old ones in the cache.</summary>
    [Fact]
    public async Task ASessionOfAnotherUserIdSetting_IsNotUsed()
    {
        var tidepool = new FakeTidepool { Readable = [AccountUserId, SharedUserId] };
        var (service, config) = Build(tidepool, Config());
        await GlucoseSync(service, config);
        tidepool.DataPaths.Clear();

        var result = await GlucoseSync(service, Config(SharedUserId));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        tidepool.DataPaths.Should().NotBeEmpty().And.OnlyContain(p => p == $"/data/{SharedUserId}");
    }

    private static TidepoolConnectorConfiguration Config(string userId = "") => new()
    {
        Username = "person@example.com",
        Password = "secret",
        UserId = userId,
    };

    private static Task<SyncResult> GlucoseSync(TidepoolConnectorService service, TidepoolConnectorConfiguration config) =>
        service.SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.Glucose] }, config, CancellationToken.None);

    private static (TidepoolConnectorService, TidepoolConnectorConfiguration) Build(
        FakeTidepool tidepool, TidepoolConnectorConfiguration config)
    {
        var resolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(null, null, FakeTidepool.Host);
        var tokens = new TidepoolAuthTokenProvider(
            new HttpClient(tidepool),
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<TidepoolAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new TidepoolConnectorService(
            new HttpClient(tidepool),
            resolver,
            NullLogger<TidepoolConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            tokens, timeProvider: TimeProvider.System);
        return (service, config);
    }

    private sealed class FakeTidepool : HttpMessageHandler
    {
        internal const string Host = "api.tidepool.example";
        private string? _live;

        /// <summary>The user ids a live session may read.</summary>
        internal string[] Readable { get; init; } = [AccountUserId];

        internal string LoginBody { get; init; } =
            $$"""{"userid":"{{AccountUserId}}","username":"person-name","emails":["second@example.com"]}""";

        internal int Logins { get; private set; }
        internal List<string> DataPaths { get; } = [];

        internal bool RefusesSignIn { get; set; }

        internal void DropSessions() => _live = null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/auth/login")
            {
                if (RefusesSignIn)
                    return Task.FromResult(Json("{}", HttpStatusCode.Unauthorized));

                Logins++;
                _live = $"session-{Logins}";
                var login = Json(LoginBody, HttpStatusCode.OK);
                login.Headers.Add(TidepoolConstants.Headers.SessionToken, _live);
                return Task.FromResult(login);
            }

            if (path.StartsWith("/data/", StringComparison.Ordinal))
            {
                lock (DataPaths)
                    DataPaths.Add(path);
                var token = request.Headers.TryGetValues(TidepoolConstants.Headers.SessionToken, out var v)
                    ? v.FirstOrDefault()
                    : null;
                var userId = path["/data/".Length..];
                if (token is null || token != _live || !Readable.Contains(userId))
                    return Task.FromResult(Json(
                        """{"status":403,"code":"data_cant_view","message":"user is not authorized to view data"}""",
                        HttpStatusCode.Forbidden));
                return Task.FromResult(Json("[]", HttpStatusCode.OK));
            }

            throw new InvalidOperationException($"The fake serves no {path}.");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
