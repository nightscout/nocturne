using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.FreeStyle.Tests.Services;

/// <summary>Whose readings a sync stores, and what LibreLinkUp is told about who asks.</summary>
public class LibreLinkUpAccountTests
{
    private const string First = "patient-1";
    private const string Second = "patient-2";

    /// <summary>
    /// An account can follow several people. The readings of the wrong one would be shown, and dosed on, as
    /// this tenant's own.
    /// </summary>
    [Theory]
    [InlineData(First, 101)]
    [InlineData(Second, 202)]
    public async Task ASync_StoresTheReadingsOfTheConfiguredPerson(string patientId, int expected)
    {
        var libre = new Libre();

        var stored = await libre.SyncAsync(patientId);

        stored.Should().ContainSingle().Which.Mgdl.Should().Be(expected);
        libre.Source.Requests.Where(r => r.Url.Contains("/graph"))
            .Should().OnlyContain(r => r.Url.Contains(patientId));
    }

    [Fact]
    public async Task ASync_StoresNothing_WhenTheAccountListsAnotherPersonThanBefore()
    {
        var libre = new Libre { Listed = [First] };
        (await libre.SyncAsync("")).Should().ContainSingle();
        libre.Listed = [Second];

        (await libre.SyncAsync("", ConnectorSyncReason.OtherPersonListed)).Should().BeEmpty();

        (await libre.SyncAsync(Second)).Should().ContainSingle().Which.Mgdl.Should().Be(202);
    }

    /// <summary>LibreLinkUp refuses a request without the token, or without the hash of the account the token is for.</summary>
    [Fact]
    public async Task EveryRead_CarriesTheTokenAndTheHashOfItsAccount()
    {
        var libre = new Libre();

        await libre.SyncAsync(First);

        libre.Headers.Should().Equal(Libre.HeadersOf("account-1"), Libre.HeadersOf("account-1"));
    }

    [Fact]
    public async Task ARefusedToken_IsReplaced_AndTheReadIsSentAgainAsTheNewAccount()
    {
        var libre = new Libre { RefusedAccount = "account-1" };

        var stored = await libre.SyncAsync(Second);

        stored.Should().ContainSingle().Which.Mgdl.Should().Be(202);
        libre.Headers.Last().Should().Be(Libre.HeadersOf("account-2"));
        libre.Logins.Should().Be(2);
    }

    /// <summary>One LibreLinkUp login that follows two people. Every sign-in gives a token of the next account id.</summary>
    private sealed class Libre
    {
        public FakeHttpHandler Source { get; } = new();
        public List<(string? Token, string? Account)> Headers { get; } = [];
        public int Logins { get; private set; }
        public string[] Listed { get; set; } = [First, Second];
        private readonly InMemoryConnectorStateStore _state = new();

        /// <summary>The account whose token no graph request is answered for.</summary>
        public string? RefusedAccount { get; init; }

        public Libre() => Source
            .On(LibreLinkUpConstants.ApiPaths.Login, _ => FakeHttpHandler.Json(
                """{"status":0,"data":{"authTicket":{"token":" """.TrimEnd() + TokenOf($"account-{++Logins}") + "\"}}}"))
            .On("/graph", request =>
            {
                Record(request);
                return RefusedAccount is { } refused && Headers[^1] == HeadersOf(refused)
                    ? FakeHttpHandler.Status(HttpStatusCode.Unauthorized)
                    : FakeHttpHandler.Json(
                        """{"data":{"connection":{"glucoseMeasurement":{"FactoryTimestamp":"1/14/2026 11:55:00 AM","ValueInMgPerDl":"""
                        + (request.RequestUri!.AbsolutePath.Contains(First) ? 101 : 202)
                        + ""","TrendArrow":3}},"graphData":[]}}""");
            })
            .On(LibreLinkUpConstants.ApiPaths.Connections, request =>
            {
                Record(request);
                var people = Listed.Select(id => $$"""{"patientId":"{{id}}","firstName":"A","lastName":"B"}""");
                return FakeHttpHandler.Json($$"""{"data":[{{string.Join(',', people)}}]}""");
            });

        public static (string? Token, string? Account) HeadersOf(string account) =>
            ($"Bearer {TokenOf(account)}", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account))));

        public async Task<IReadOnlyList<SensorGlucose>> SyncAsync(string patientId, ConnectorSyncReason? stopped = null)
        {
            var store = new StoringConnectorPublisher(_state);
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 14, 12, 0, 0, TimeSpan.Zero));
            var resolver = new ConnectorServerResolver<LibreLinkUpConnectorConfiguration>(
                null, null, LibreLinkUpConstants.ServerOf("EU"));
            using var http = new HttpClient(Source, disposeHandler: false);
            using var provider = new LibreLinkAuthTokenProvider(
                http, new ConnectorTokenCache(clock), resolver, ResolvedTenant.Accessor(),
                NullLogger<LibreLinkAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), timeProvider: clock);
            var service = new LibreConnectorService(
                http, resolver, NullLogger<LibreConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
                provider, clock, store);

            var result = await service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose] },
                new LibreLinkUpConnectorConfiguration
                {
                    Username = "someone@example.com", Password = "hunter2", PatientId = patientId,
                },
                CancellationToken.None);

            result.Reason.Should().Be(stopped, string.Join("; ", result.Errors));
            result.Success.Should().Be(stopped is null);
            return [.. store.Stored.Values.OfType<SensorGlucose>()];
        }

        private void Record(HttpRequestMessage request) =>
            Headers.Add((
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Account-Id", out var account) ? account.Single() : null));

        private static string TokenOf(string account) =>
            $"{Encoded("""{"alg":"none"}""")}.{Encoded($$"""{"id":"{{account}}"}""")}.";

        private static string Encoded(string json) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
