using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>
/// The user ID the connector sends as <c>mfp-user-id</c>: the one MyFitnessPal issued with the
/// token, else the stored one when the token names no account, each without the whitespace around
/// it. An ID a header cannot carry fails the sign-in and is not stored, and the rotated refresh token
/// is stored all the same.
/// </summary>
public class MyFitnessPalUserIdHeaderTests
{
    private const string TokenForNoAccount = """{"access_token":"token","refresh_token":"refresh","expires_in":7200}""";

    private static readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 7, 20, 10, 0, 0, TimeSpan.Zero));

    private static SyncRequest FoodRequest() => new() { DataTypes = [SyncDataType.Food] };

    private static string TokenFor(string userIdAsJson) =>
        $$"""{"access_token":"token","refresh_token":"refresh","expires_in":7200,"user_id":"{{userIdAsJson}}"}""";

    [Theory]
    [InlineData("12345")]
    [InlineData("a !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~z")]
    public async Task StoredUserIdAHeaderCarries_IsSentAsStored(string userId)
    {
        var source = new RecordingSource(TokenForNoAccount);
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        fixture.Config.UserId = userId;

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        source.UserIdsSent.Should().NotBeEmpty().And.OnlyContain(sent => sent == userId);
    }

    [Theory]
    [InlineData("12\r\n345")]
    [InlineData("12\0345")]
    [InlineData("12é45")]
    public async Task StoredUserIdNoHeaderCarries_IssuedIdIsSentAndStored(string stored)
    {
        var source = new RecordingSource(TokenFor("67890"));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        fixture.Config.UserId = stored;

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        source.UserIdsSent.Should().NotBeEmpty().And.OnlyContain(sent => sent == "67890");
        fixture.Secrets.Saved.Should().ContainSingle().Which.Should().Contain("userId", "67890");
    }

    [Theory]
    [InlineData("u1\\r\\nu2")]
    [InlineData("u1\\u0000u2")]
    [InlineData("u1\\u00e9")]
    public async Task IssuedUserIdNoHeaderCarries_FailsTheSignInAndStoresOnlyTheRotatedRefreshToken(string issuedAsJson)
    {
        var source = new RecordingSource(TokenFor(issuedAsJson));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        fixture.Config.UserId = "12345";

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        source.Paths.Should().Equal(MyFitnessPalConstants.Endpoints.Token);
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        fixture.Config.UserId.Should().Be("12345");
        ShouldHaveStored(fixture, refreshToken: "refresh", userId: "12345");
    }

    /// <summary>
    /// A refresh answer names no account, so the stored ID is sent. Bound without the whitespace
    /// around it, a stored ID with a line break after it is sent bare.
    /// </summary>
    [Theory]
    [InlineData("12345\n")]
    [InlineData("12345\r\n")]
    [InlineData(" \t12345 ")]
    public async Task StoredUserIdInWhitespace_IsSentBare(string stored)
    {
        var source = new RecordingSource(TokenForNoAccount);
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        ConnectorConfigurationBinder.ApplySecretsToConfig(
            new Dictionary<string, string> { ["userId"] = stored }, fixture.Config);

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        source.UserIdsSent.Should().NotBeEmpty().And.OnlyContain(sent => sent == "12345");
        ShouldHaveStored(fixture, refreshToken: "refresh", userId: "12345");
    }

    [Fact]
    public async Task IssuedUserIdInWhitespace_IsSentBare()
    {
        var source = new RecordingSource(TokenFor("67890\\n"));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue();
        source.UserIdsSent.Should().NotBeEmpty().And.OnlyContain(sent => sent == "67890");
    }

    /// <summary>
    /// A refresh answer names no account and the stored ID has a character no header carries
    /// within it. The rotated refresh token is still stored, or an account with no password could
    /// not sign in again.
    /// </summary>
    [Fact]
    public async Task StoredUserIdNoHeaderCarries_TokenNamesNoAccount_FailsAndStoresTheRotatedRefreshToken()
    {
        var source = new RecordingSource(TokenForNoAccount);
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        fixture.Config.Password = null;
        fixture.Config.RefreshToken = "old-refresh";
        fixture.Config.UserId = "12\r\n345";

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        source.Paths.Should().Equal(MyFitnessPalConstants.Endpoints.Token);
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInSavedAccountUnusable);
        ConnectorErrorCategory.Classify(false, null, result.Message).Should().Be(ConnectorErrorCategory.Config);
        fixture.Config.RefreshToken.Should().Be("refresh");
        ShouldHaveStored(fixture, refreshToken: "refresh", userId: "12\r\n345");
    }

    /// <summary>
    /// A refused account leaves no session behind, so the next sync signs in again and takes the
    /// account the new token answer names.
    /// </summary>
    [Theory]
    [InlineData("u1\\r\\nu2")]
    [InlineData(null)]
    public async Task RefusedAccount_TheNextSyncSignsInAgain(string? firstIssuedAsJson)
    {
        var source = new RecordingSource(
            firstIssuedAsJson is null ? TokenForNoAccount : TokenFor(firstIssuedAsJson),
            TokenFor("67890"));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);

        var first = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);
        var second = await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        first.Success.Should().BeFalse();
        first.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        second.Success.Should().BeTrue();
        source.Paths.Count(path => path == MyFitnessPalConstants.Endpoints.Token).Should().Be(2);
        source.UserIdsSent.Should().NotBeEmpty().And.OnlyContain(sent => sent == "67890");
    }

    [Theory]
    [InlineData(MyFitnessPalConstants.Endpoints.GraphQl)]
    [InlineData(MyFitnessPalConstants.Endpoints.Diary)]
    public async Task EachHost_IsSentTheTokenTheAccountAndTheClient(string path)
    {
        var source = new RecordingSource(TokenFor("67890"));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [], source: source);

        await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        var headers = source.Sent.Should().ContainSingle(sent => sent.Path == path).Which.Headers;
        headers.Should().Contain(new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer token",
            [MyFitnessPalConstants.Headers.UserId] = "67890",
            [MyFitnessPalConstants.Headers.ClientId] = MyFitnessPalConstants.ClientId,
        });
        using var client = JsonDocument.Parse(Convert.FromBase64String(headers[MyFitnessPalConstants.Headers.ClientMetadata]));
        client.RootElement.GetProperty("device-id").GetString().Should().NotBeNullOrEmpty();
        client.RootElement.GetProperty("app-version").GetString().Should().Be(MyFitnessPalConstants.AppVersion);
    }

    [Fact]
    public async Task TheDiaryRequest_CarriesItsQuery()
    {
        var source = new RecordingSource(TokenFor("67890"));
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [], source: source);

        await fixture.Service.SyncDataAsync(FoodRequest(), fixture.Config, CancellationToken.None);

        using var body = JsonDocument.Parse(
            source.Sent.Should().ContainSingle(sent => sent.Path == MyFitnessPalConstants.Endpoints.GraphQl).Which.Body);
        body.RootElement.GetProperty("operationName").GetString()
            .Should().Be(MyFitnessPalConstants.SyncFoodDiaryEntriesOperationName);
        body.RootElement.GetProperty("query").GetString().Should().Be(MyFitnessPalConstants.SyncFoodDiaryEntriesDocument);
        body.RootElement.GetProperty("variables").GetProperty("input").GetProperty("syncResources")
            .GetProperty("foodDiaryEntrySyncResource").GetProperty("paginationInput").GetProperty("last").GetInt32()
            .Should().Be(MyFitnessPalConstants.PageSize);
    }

    /// <summary>
    /// The stored refresh token and user ID outlive a change of username, and would go on reading the
    /// old account's diary.
    /// </summary>
    [Theory]
    [InlineData("old@example.com", "other@example.com", false)]
    [InlineData("old@example.com", " Old@Example.com", true)]
    [InlineData(null, "other@example.com", true)]
    public async Task StoredRefreshToken_IsUsedOnlyForTheUsernameBesideIt(
        string? storedFor, string username, bool isUsed)
    {
        var source = new RecordingSource(TokenForNoAccount);
        var fixture = new MyFitnessPalClockTests.Fixture(Clock, [("lunch", "2026-07-18")], source: source);
        var stored = new Dictionary<string, string> { ["refreshToken"] = "stored-refresh", ["userId"] = "12345" };
        if (storedFor is not null)
            stored["refreshTokenUsername"] = storedFor;
        fixture.Secrets.Current = stored;
        var config = fixture.Secrets.ReadInto(new MyFitnessPalConnectorConfiguration
        {
            Username = username,
            RefreshToken = "stored-refresh",
            RefreshTokenUsername = storedFor,
            UserId = "12345",
        });

        var result = await fixture.Service.SyncDataAsync(FoodRequest(), config, CancellationToken.None);

        result.Success.Should().Be(isUsed);
        if (isUsed)
        {
            fixture.Secrets.Current.Should().Contain("refreshToken", "refresh")
                .And.Contain("refreshTokenUsername", username);
            return;
        }

        result.Reason.Should().Be(ConnectorSyncReason.SignInReconnectRequired);
        source.Paths.Should().BeEmpty();
        fixture.Secrets.Saved.Should().BeEmpty();
    }

    private static void ShouldHaveStored(MyFitnessPalClockTests.Fixture fixture, string refreshToken, string userId) =>
        fixture.Secrets.Saved.Should().ContainSingle().Which.Should()
            .Contain("refreshToken", refreshToken).And.Contain("userId", userId);

    /// <summary>MyFitnessPal with one token answer, keeping the path, headers and body of each request it receives.</summary>
    private sealed class RecordingSource(params string[] tokenBodies) : DelegatingHandler(
        new MyFitnessPalClockTests.DiaryHandler([("lunch", "2026-07-18")]))
    {
        private int _tokenRequests;

        public List<(string Path, Dictionary<string, string> Headers, string Body)> Sent { get; } = [];

        public IEnumerable<string> Paths => Sent.Select(sent => sent.Path);

        public IEnumerable<string> UserIdsSent => Sent
            .Where(sent => sent.Headers.ContainsKey(MyFitnessPalConstants.Headers.UserId))
            .Select(sent => sent.Headers[MyFitnessPalConstants.Headers.UserId]);

        /// <summary>Each token request gets the next of the token answers, and the last one from then on.</summary>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Sent.Add((
                path,
                request.Headers.NonValidated.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));

            if (path != MyFitnessPalConstants.Endpoints.Token)
                return await base.SendAsync(request, cancellationToken);

            var body = tokenBodies[Math.Min(_tokenRequests++, tokenBodies.Length - 1)];
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
