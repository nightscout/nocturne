using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// With the region set to Auto, the sign-in asks Glooko which server holds the account and signs in
/// there. The session's cookie belongs to that server, so the sync sends every request to it. A
/// configured region is used as given.
/// </summary>
public class GlookoRegionLookupTests
{
    private const string Email = "someone@example.com";

    [Fact]
    public async Task Auto_SignsInOnTheServerTheLookupNames_AndRecordsItsRegion()
    {
        var handler = new SignInHandler(() => Lookup("https://de-fr.patient-api.glooko.com"));
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto, "  SomeOne@Example.com "));

        token.Should().NotBeNull();
        handler.Lookups.Should().ContainSingle()
            .Which.Query.Should().Be($"?emailHash={Sha256Hex(Email)}", "the hash is of the trimmed, lowercased email");
        handler.SignIns.Should().ContainSingle().Which.Host.Should().Be("de-fr.api.glooko.com");
        (await provider.GetCachedSessionAsync())!.Metadata!
            .Should().Contain(GlookoAuthTokenProvider.RegionMetadataKey, GlookoConstants.RegionDEFR);
    }

    public static TheoryData<string, Func<HttpResponseMessage>> FailedLookups() => new()
    {
        { "server error", () => new HttpResponseMessage(HttpStatusCode.InternalServerError) },
        { "transport failure", () => throw new HttpRequestException("connection reset") },
        { "unknown region", () => Lookup("https://jp.patient-api.glooko.com") },
        { "no api base", () => Json("{\"urls\":{}}") },
        { "not json", () => Json("<html></html>") },
    };

    /// <summary>The lookup only chooses a server, so a failed one leaves the sign-in to the fallback.</summary>
    [Theory]
    [MemberData(nameof(FailedLookups))]
    public async Task Auto_LookupGivesNoRegion_SignsInOnTheDefaultRegion(string _, Func<HttpResponseMessage> lookup)
    {
        var handler = new SignInHandler(lookup);
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto));

        token.Should().NotBeNull();
        handler.SignIns.Should().ContainSingle().Which.Host.Should().Be("api.glooko.com");
        (await provider.GetCachedSessionAsync())!.Metadata!
            .Should().Contain(GlookoAuthTokenProvider.RegionMetadataKey, GlookoConstants.DefaultRegion);
    }

    [Fact]
    public async Task Auto_LookupFinallyRefused_IsNotSignedInOnAGuessAndNamesTheRefusal()
    {
        const string reason = "Nocturne will not send requests to that address.";
        var handler = new SignInHandler(() => throw new OutboundRefusedException(reason, isFinal: true));
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto));

        token.Should().BeNull();
        handler.SignIns.Should().BeEmpty("a lookup that will never be sent is not a reason to guess a region");
        provider.SignInFailureReason.Should().Be(reason);
    }

    [Fact]
    public async Task ConfiguredRegion_SignsInThereWithoutTheLookup()
    {
        var handler = new SignInHandler(() => Lookup("https://us.patient-api.glooko.com"));
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));

        token.Should().NotBeNull();
        handler.Lookups.Should().BeEmpty();
        handler.SignIns.Should().ContainSingle().Which.Host.Should().Be("eu.api.glooko.com");
        (await provider.GetCachedSessionAsync())!.Metadata!
            .Should().Contain(GlookoAuthTokenProvider.RegionMetadataKey, GlookoConstants.RegionEU);
    }

    /// <summary>
    /// A configured region that refuses the sign-in asks the lookup once. The refusal stands, and
    /// names the region the lookup gives: the sign-in is neither sent again nor moved to another server.
    /// </summary>
    [Fact]
    public async Task ConfiguredRegionRefused_NamesTheRegionTheLookupGives()
    {
        var handler = new SignInHandler(() => Lookup("https://de-fr.patient-api.glooko.com"), refuses: true);
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));

        token.Should().BeNull();
        handler.SignIns.Should().ContainSingle().Which.Host.Should().Be("eu.api.glooko.com");
        handler.Lookups.Should().ContainSingle();
        provider.SignInFailureReason.Should().Contain("did not accept this sign-in")
            .And.Contain("set the server to DE-FR or Automatic");
    }

    [Fact]
    public async Task ConfiguredRegionRefused_LookupGivesTheSameRegion_AddsNoHint()
    {
        var handler = new SignInHandler(() => Lookup("https://eu.patient-api.glooko.com"), refuses: true);
        var provider = Provider(handler);

        await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));

        provider.SignInFailureReason.Should().Contain("did not accept this sign-in")
            .And.NotContain("region lookup");
    }

    /// <summary>The hint belongs to the login that found it; the next login starts without one.</summary>
    [Fact]
    public async Task ARefusalHint_DoesNotOutliveItsLogin()
    {
        var lookups = 0;
        var handler = new SignInHandler(
            () => Lookup(++lookups == 1 ? "https://de-fr.patient-api.glooko.com" : "https://eu.patient-api.glooko.com"),
            refuses: true);
        var provider = Provider(handler);

        await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));
        provider.SignInFailureReason.Should().Contain("DE-FR");

        await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));
        provider.SignInFailureReason.Should().Contain("did not accept this sign-in").And.NotContain("DE-FR");
    }

    /// <summary>The hint is only a hint: a lookup that fails leaves the refusal as it was.</summary>
    [Fact]
    public async Task ConfiguredRegionRefused_LookupFails_StillReportsTheRefusal()
    {
        var handler = new SignInHandler(() => throw new HttpRequestException("connection reset"), refuses: true);
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionEU));

        token.Should().BeNull();
        handler.SignIns.Should().ContainSingle();
        provider.SignInFailureReason.Should().Contain("did not accept this sign-in").And.NotContain("region lookup");
    }

    /// <summary>
    /// With no region from the lookup, the fallback server is a guess, and its 401 may mean the
    /// account is on another server. That is not reported as refused credentials, which would send
    /// the tenant to change a password that works.
    /// </summary>
    [Theory]
    [MemberData(nameof(FailedLookups))]
    public async Task Auto_LookupGivesNoRegion_AndTheFallbackRefuses_IsNotReportedAsRefusedCredentials(
        string _, Func<HttpResponseMessage> lookup)
    {
        var handler = new SignInHandler(lookup, refuses: true);
        var provider = Provider(handler);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto));

        token.Should().BeNull();
        handler.SignIns.Should().ContainSingle("a 401 is not retried").Which.Host.Should().Be("api.glooko.com");
        provider.SignInFailureReason.Should().Contain("usually temporary").And.NotContain("did not accept");
    }

    [Fact]
    public async Task Auto_LookupNamesARegionThatRefuses_IsReportedAsRefusedCredentials()
    {
        var handler = new SignInHandler(() => Lookup("https://eu.patient-api.glooko.com"), refuses: true);
        var provider = Provider(handler);

        await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto));

        handler.SignIns.Should().ContainSingle().Which.Host.Should().Be("eu.api.glooko.com");
        provider.SignInFailureReason.Should().Contain("did not accept this sign-in");
    }

    /// <summary>
    /// The lookup is sent on its own client, so it never goes through the sign-in client's retries
    /// or counts toward its circuit breaker.
    /// </summary>
    [Fact]
    public async Task TheLookup_IsSentOnItsOwnClient()
    {
        var signIn = new SignInHandler(() => throw new InvalidOperationException("the lookup reached the sign-in client"));
        var lookup = new SignInHandler(() => Lookup("https://ca.patient-api.glooko.com"));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(GlookoAuthTokenProvider.RegionLookupClientName))
            .Returns(() => new HttpClient(lookup));
        var provider = Provider(signIn, factory.Object);

        var token = await provider.GetValidTokenAsync(Config(GlookoConstants.RegionAuto));

        token.Should().NotBeNull();
        lookup.Lookups.Should().ContainSingle();
        signIn.Lookups.Should().BeEmpty();
        signIn.SignIns.Should().ContainSingle().Which.Host.Should().Be("ca.api.glooko.com");
    }

    [Fact]
    public async Task Sync_SendsEveryRequestToTheRegionTheSessionSignedInOn()
    {
        var handler = new GlookoEndpointHandler();
        var service = GlookoSyncHarness.Service(
            handler, tokenProvider: new StaticGlookoTokenProvider(region: GlookoConstants.RegionDEFR));
        var config = new GlookoConnectorConfiguration
        {
            ConnectSource = ConnectSource.Glooko,
            Email = Email,
            Password = "hunter2",
            Server = GlookoConstants.RegionAuto,
            UseV3Api = true,
        };

        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses], From = DateTime.UtcNow.AddDays(-3) },
            config, CancellationToken.None);

        handler.Hosts.Should().Equal("de-fr.api.glooko.com");
    }

    private static GlookoConnectorConfiguration Config(string server, string email = Email) => new()
    {
        Email = email,
        Password = "hunter2",
        Server = server,
        UseV3Api = false,
        MaxRetryAttempts = 3,
    };

    private static GlookoAuthTokenProvider Provider(SignInHandler handler, IHttpClientFactory? httpClientFactory = null)
    {
        var retryDelay = new Mock<IRetryDelayStrategy>();
        retryDelay.Setup(r => r.ApplyRetryDelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new GlookoAuthTokenProvider(
            new HttpClient(handler),
            new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            ResolvedTenant.Accessor(),
            NullLogger<GlookoAuthTokenProvider>.Instance,
            retryDelay.Object,
            httpClientFactory: httpClientFactory, timeProvider: TimeProvider.System);
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static HttpResponseMessage Lookup(string apiBase) =>
        Json($"{{\"urls\":{{\"apiBase\":\"{apiBase}\",\"webApp\":\"https://eu.my.glooko.com\"}}}}");

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    /// <summary>
    /// Answers the region lookup from <paramref name="lookup"/> and a V2 sign-in with a session, or a
    /// 401 when built to refuse, recording the URI of each.
    /// </summary>
    private sealed class SignInHandler(Func<HttpResponseMessage> lookup, bool refuses = false) : HttpMessageHandler
    {
        public List<Uri> Lookups { get; } = [];
        public List<Uri> SignIns { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "global.api.glooko.com")
            {
                Lookups.Add(uri);
                return Task.FromResult(lookup());
            }

            SignIns.Add(uri);
            if (refuses)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            var response = Json("{\"userLogin\":{\"glookoCode\":\"blue-duke-4165\"}}");
            response.Headers.TryAddWithoutValidation(
                "Set-Cookie", $"{GlookoConstants.SessionCookieName}=session-abc; Path=/; HttpOnly");
            return Task.FromResult(response);
        }
    }
}
