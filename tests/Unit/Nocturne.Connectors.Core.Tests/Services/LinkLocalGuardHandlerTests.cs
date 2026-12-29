using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector base URL is tenant configuration, so it is supplied by whoever was signed in, and
/// the fetch leaves from inside the deployment's network with its outcome reported back through
/// connector status. The guard sits on every connector HttpClient so the check cannot be skipped
/// by a configuration row that was already stored.
/// </summary>
public class LinkLocalGuardHandlerTests
{
    private static readonly OutboundDestination.AddressResolver Unresolvable =
        (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([]);

    private static OutboundDestination.AddressResolver ResolvesTo(string address) =>
        (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse(address)]);

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("http://169.254.170.2/v2/credentials")]
    public async Task Refuses_ALinkLocalTarget(string url)
    {
        var client = BuildClient(Unresolvable, out var reachedTransport);

        var act = async () => await client.GetAsync(url);

        (await act.Should().ThrowAsync<OutboundRefusedException>()
            .WithMessage("*link-local*")).Which.IsFinal.Should().BeTrue();
        reachedTransport().Should().BeFalse("the request must not leave the process");
    }

    private sealed class FixedRule(bool permits) : IPrivateAddressRule
    {
        public int Asked { get; private set; }

        public ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct)
        {
            Asked++;
            return ValueTask.FromResult(permits);
        }
    }

    /// <summary>Records whether each request it answers carries the permit the pinned transport reads.</summary>
    private sealed class PermitRecorder : HttpMessageHandler
    {
        public List<bool> Permitted { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Permitted.Add(request.Options.TryGetValue(PrivateAddressPermit.RequestOption, out var permitted) && permitted);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static async Task<(IReadOnlyList<bool> Sent, FixedRule Rule, OutboundRefusedException? Refusal)> SendUnderAsync(
        bool permits, string address)
    {
        var rule = new FixedRule(permits);
        var transport = new PermitRecorder();
        using var client = new HttpClient(new LinkLocalGuardHandler(
            NullLogger<LinkLocalGuardHandler>.Instance, ResolvesTo(address), rule) { InnerHandler = transport });
        try
        {
            using var response = await client.GetAsync("http://nightscout.example/api/v1/status");
            return (transport.Permitted, rule, null);
        }
        catch (OutboundRefusedException ex)
        {
            return (transport.Permitted, rule, ex);
        }
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("127.0.0.1")]
    [InlineData("172.18.0.4")]
    [InlineData("fd12::7")]
    public async Task APrivateAddress_IsReachedOnlyWhereTheRulePermitsIt(string address)
    {
        var (sent, _, refusal) = await SendUnderAsync(permits: true, address);
        sent.Should().Equal(true);
        refusal.Should().BeNull();

        (sent, _, refusal) = await SendUnderAsync(permits: false, address);
        sent.Should().BeEmpty();
        refusal!.IsFinal.Should().BeTrue();
        refusal.IsPrivateAddress.Should().BeTrue();
        ConnectorFaults.ReasonOf(refusal).Should().Be(Nocturne.Core.Models.Connectors.ConnectorSyncReason.PrivateAddressNotAllowed);
    }

    private sealed class PermitOnlyRule : IPrivateAddressRule
    {
        public ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct) =>
            ValueTask.FromResult(PrivateAddressPermit.Covers(target));
    }

    /// <summary>
    /// Requests <c>http://home.example/x</c>, which sends on to <paramref name="location"/>, under the permit for
    /// <c>http://home.example</c>. The names of <c>.example</c> are private except <c>public.example</c>.
    /// </summary>
    private static async Task<(ScriptedHandler Transport, OutboundRefusedException? Refusal)> SendOnFromHomeAsync(string location)
    {
        var transport = new ScriptedHandler { Redirects = { ["http://home.example/x"] = (HttpStatusCode.Found, location) } };
        using var client = new HttpClient(new LinkLocalGuardHandler(
            NullLogger<LinkLocalGuardHandler>.Instance,
            (host, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>(
                [IPAddress.Parse(host == "public.example" ? "93.184.216.34" : "192.168.1.20")]),
            new PermitOnlyRule()) { InnerHandler = transport });
        using var permit = PrivateAddressPermit.Enter(["http://home.example"]);
        try
        {
            using var response = await client.GetAsync("http://home.example/x");
            return (transport, null);
        }
        catch (OutboundRefusedException ex)
        {
            return (transport, ex);
        }
    }

    [Theory]
    [InlineData("http://other.example/x")]
    [InlineData("http://home.example:5432/x")]
    [InlineData("https://home.example:8443/x")]
    public async Task ARedirectFromAPermittedAddress_IsNotFollowedToAnotherPrivateOne(string location)
    {
        var (transport, refusal) = await SendOnFromHomeAsync(location);

        refusal!.IsPrivateAddress.Should().BeTrue();
        transport.Permitted.Should().Equal(true);
    }

    [Theory]
    [InlineData("http://home.example/y", true)]
    [InlineData("https://home.example/x", true)]
    [InlineData("https://public.example/x", false)]
    public async Task ARedirectFromAPermittedAddress_IsFollowedWithThePermitOfItsOwnTarget(string location, bool permitted)
    {
        var (transport, refusal) = await SendOnFromHomeAsync(location);

        refusal.Should().BeNull();
        transport.Permitted.Should().Equal(true, permitted);
    }

    [Fact]
    public async Task APublicAddress_DoesNotAskTheRule()
    {
        var (sent, rule, _) = await SendUnderAsync(permits: false, "93.184.216.34");

        sent.Should().Equal(false);
        rule.Asked.Should().Be(0);
    }

    [Fact]
    public async Task ALinkLocalAddress_IsRefusedWhateverTheRuleSays()
    {
        var (sent, _, refusal) = await SendUnderAsync(permits: true, "169.254.169.254");

        sent.Should().BeEmpty();
        refusal!.IsPrivateAddress.Should().BeFalse();
    }

    [Fact]
    public async Task Reports_AnUnresolvableHostAsNotFound()
    {
        // A typo in someone's own Nightscout address fails the same check a forbidden address
        // does. Told the address is link-local, they read it as their site being refused on
        // security grounds and go looking for the wrong problem.
        var client = BuildClient(Unresolvable, out var reachedTransport);

        var act = async () => await client.GetAsync("https://mynightscout.exampl/api/v1/status");

        // The type is load-bearing: a caller that translates fetch failures into its own wording
        // has to be able to tell this refusal from an ordinary transport error and pass it through.
        await act.Should().ThrowAsync<OutboundRefusedException>()
            .WithMessage("*Could not find 'mynightscout.exampl'*");
        var refusal = (await act.Should().ThrowAsync<OutboundRefusedException>()).Which;
        refusal.Message.Should().NotContain("link-local");
        refusal.IsFinal.Should().BeFalse("a name that does not resolve can resolve a moment later");
        reachedTransport().Should().BeFalse();
    }

    [Fact]
    public async Task Refuses_ANameThatAnswersAPublicAndALinkLocalAddress()
    {
        OutboundDestination.AddressResolver both = (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>(
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("169.254.169.254")]);
        var client = BuildClient(both, out var reachedTransport);

        var act = async () => await client.GetAsync("https://mynightscout.example/api/v1/status");

        (await act.Should().ThrowAsync<OutboundRefusedException>()
            .WithMessage("*link-local*")).Which.IsFinal.Should().BeTrue();
        reachedTransport().Should().BeFalse();
    }

    [Fact]
    public async Task ALookupThatAnswersNothingOnce_IsNotAFinalRefusal()
    {
        var lookups = 0;
        OutboundDestination.AddressResolver answersTheSecondTime = (_, _) =>
            ValueTask.FromResult<IReadOnlyList<IPAddress>>(
                ++lookups == 1 ? [] : [IPAddress.Parse("93.184.216.34")]);
        var client = BuildClient(answersTheSecondTime, out var reachedTransport);

        var act = async () => await client.GetAsync("https://mynightscout.example/api/v1/status");

        var refusal = (await act.Should().ThrowAsync<OutboundRefusedException>()).Which;
        refusal.IsFinal.Should().BeFalse("a lookup that failed can answer on the next attempt");
        refusal.Message.Should().StartWith("Could not find 'mynightscout.example'");
        lookups.Should().Be(1);
        reachedTransport().Should().BeFalse();
    }

    [Theory]
    [InlineData("ftp://mynightscout.example/entries")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/api/v1/entries")]
    public async Task Refuses_ATargetThatIsNotAnAbsoluteHttpAddress_WithItsOwnRule(string url)
    {
        var invoker = BuildInvoker(ResolvesTo("93.184.216.34"), out var reachedTransport);

        var act = async () => await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.RelativeOrAbsolute)), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<OutboundRefusedException>()).Which;
        refusal.Message.Should().Be(
            "Refusing to send the request: a connector reaches only http and https addresses.");
        refusal.IsFinal.Should().BeTrue();
        reachedTransport().Should().BeFalse();
    }

    [Fact]
    public async Task Refuses_AHostnameResolvingToTheMetadataEndpoint()
    {
        var client = BuildClient(ResolvesTo("169.254.169.254"), out var reachedTransport);

        var act = async () => await client.GetAsync("http://metadata.example/token");

        await act.Should().ThrowAsync<HttpRequestException>();
        reachedTransport().Should().BeFalse();
    }

    [Theory]
    [InlineData("http://172.18.0.4:1337/api/v1/entries.json", null)]  // sibling container
    [InlineData("http://192.168.1.50:1337/api/v1/entries.json", null)] // LAN
    [InlineData("http://127.0.0.1:1337/api/v1/entries.json", null)]    // same box
    [InlineData("http://nightscout:1337/api/v1/entries.json", "172.18.0.4")]
    [InlineData("https://mynightscout.example/api/v1/entries.json", "93.184.216.34")]
    public async Task Allows_APrivateOrPublicTarget(string url, string? resolvesTo)
    {
        // Self-hosters point the Nightscout connector at a Nightscout on the same Docker network,
        // the LAN, or localhost. Requiring public routability here would break those installs,
        // which is why this guard is narrower than the webhook policy.
        // An IP literal never reaches the resolver; a hostname does, and must resolve to
        // something, because an unresolvable name fails closed.
        var client = BuildClient(
            resolvesTo is null ? Unresolvable : ResolvesTo(resolvesTo), out var reachedTransport);

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        reachedTransport().Should().BeTrue();
    }

    [Theory]
    [InlineData("ws://169.254.169.254/socket.io/?EIO=4&transport=websocket", null)]
    [InlineData("wss://169.254.170.2/socket.io/?EIO=4&transport=websocket", null)]
    [InlineData("wss://metadata.example/socket.io/?EIO=4&transport=websocket", "169.254.169.254")]
    public async Task Refuses_ALinkLocalWebSocketTarget(string url, string? resolvesTo)
    {
        var invoker = BuildInvoker(resolvesTo is null ? Unresolvable : ResolvesTo(resolvesTo), out var reachedTransport);

        var act = async () => await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), CancellationToken.None);

        await act.Should().ThrowAsync<OutboundRefusedException>().WithMessage("*link-local*");
        reachedTransport().Should().BeFalse();
    }

    [Theory]
    [InlineData("ws://127.0.0.1:1337/socket.io/?EIO=4&transport=websocket", null)]
    [InlineData("wss://mynightscout.example/socket.io/?EIO=4&transport=websocket", "93.184.216.34")]
    public async Task Allows_APrivateOrPublicWebSocketTarget(string url, string? resolvesTo)
    {
        var invoker = BuildInvoker(resolvesTo is null ? Unresolvable : ResolvesTo(resolvesTo), out var reachedTransport);

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        reachedTransport().Should().BeTrue();
    }

    [Fact]
    public async Task TwoRequestsToOneHost_ThroughTheGuardAsDiRegistersIt_ResolveOnce()
    {
        var lookups = 0;
        var cache = new CachedAddressResolver(
            (_, _) =>
            {
                lookups++;
                return ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("93.184.216.34")]);
            },
            new FakeTimeProvider());
        var transport = new ScriptedHandler();
        var guard = new LinkLocalGuardHandler(NullLogger<LinkLocalGuardHandler>.Instance, cache, new EveryPrivateAddress())
        {
            InnerHandler = transport,
        };
        var client = new HttpClient(guard);

        await client.GetAsync("https://ns.example/api/v1/status");
        await client.GetAsync("https://ns.example/api/v1/entries");

        lookups.Should().Be(1);
        transport.Requested.Should().HaveCount(2);
    }

    [Fact]
    public async Task ARedirectToALinkLocalHost_IsStillRefused_WhenTheFirstHostsAnswerIsCached()
    {
        var cache = new CachedAddressResolver(
            (host, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>(
                [IPAddress.Parse(host == "ns.example" ? "93.184.216.34" : "169.254.169.254")]),
            new FakeTimeProvider());
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://ns.example/start"] = (HttpStatusCode.Found, "https://metadata.example/latest"),
            },
        };
        var client = new HttpClient(new LinkLocalGuardHandler(NullLogger<LinkLocalGuardHandler>.Instance, cache, new EveryPrivateAddress())
        {
            InnerHandler = transport,
        });
        (await client.GetAsync("https://ns.example/ok")).StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Clear();

        var act = async () => await client.GetAsync("https://ns.example/start");

        await act.Should().ThrowAsync<OutboundRefusedException>().WithMessage("*link-local*");
        transport.Requested.Should().Equal(["https://ns.example/start"]);
    }

    #region Redirects

    // The guard sits above the transport, so it only ever sees the initial RequestUri. With the
    // transport following 3xx itself, an allowed host answering 307 with a link-local Location
    // would be fetched from inside the network beneath the guard, and connector status would
    // report the outcome — the whole check bypassed by one response header. The transport has
    // redirects disabled and the guard follows them itself, re-checking every hop.

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Refuses_ALinkLocalRedirectTarget(HttpStatusCode status)
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://attacker.example/start"] =
                    (status, "http://169.254.169.254/latest/meta-data/iam/security-credentials/"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.GetAsync("https://attacker.example/start");

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*link-local*");
        // The first hop is allowed; the redirect target must never be requested.
        transport.Requested.Should().Equal(["https://attacker.example/start"]);
    }

    [Fact]
    public async Task Refuses_ALinkLocalTargetReachedThroughSeveralRedirects()
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://a.example/"] = (HttpStatusCode.Found, "https://b.example/"),
                ["https://b.example/"] = (HttpStatusCode.Found, "http://169.254.169.254/"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.GetAsync("https://a.example/");

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*link-local*");
        transport.Requested.Should().Equal("https://a.example/", "https://b.example/");
    }

    [Fact]
    public async Task Follows_AnHttpToHttpsRedirect()
    {
        // A Nightscout behind an http-to-https redirect is an ordinary config, which is why the
        // fix is per-hop re-checking rather than refusing redirects outright.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["http://mynightscout.example/api/v1/entries.json"] =
                    (HttpStatusCode.MovedPermanently, "https://mynightscout.example/api/v1/entries.json"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var response = await client.GetAsync("http://mynightscout.example/api/v1/entries.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal(
            "http://mynightscout.example/api/v1/entries.json",
            "https://mynightscout.example/api/v1/entries.json");
    }

    [Fact]
    public async Task Follows_ARelativeRedirect()
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/old"] = (HttpStatusCode.Found, "/new") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var response = await client.GetAsync("https://ns.example/old");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://ns.example/old", "https://ns.example/new");
    }

    [Theory]
    [InlineData("https:a.example/x")]
    [InlineData("https:/a.example/x")]
    public async Task Returns_ARedirectWhoseLocationDoesNotParse_Unfollowed(string location)
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["http://ns.example/old"] = (HttpStatusCode.Found, location) },
        };
        var logger = new RecordingLogger();
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport, logger);

        var response = await client.GetAsync("http://ns.example/old");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        transport.Requested.Should().Equal("http://ns.example/old");
        logger.Messages.Should().ContainSingle().Which
            .Should().Contain("302").And.Contain("did not parse").And.NotContain("a.example");
    }

    /// <summary>
    /// A Location in the request's own scheme with no authority is a path on the origin, as a
    /// browser reads it.
    /// </summary>
    [Theory]
    [InlineData("https:a.example/x")]
    [InlineData("https:/a.example/x")]
    public async Task Follows_ALocationInTheRequestsSchemeWithoutAHost_AsAPathOnTheOrigin(string location)
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/old"] = (HttpStatusCode.Found, location) },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var response = await client.GetAsync("https://ns.example/old");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://ns.example/old", "https://ns.example/a.example/x");
    }

    [Fact]
    public async Task DropsCredentialHeaders_WhenARedirectCrossesOrigin()
    {
        // The connector sends the tenant's api-secret. A configured host that redirects elsewhere
        // must not hand it to the redirect target.
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/x"] = (HttpStatusCode.Found, "https://elsewhere.example/x") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Get, "https://ns.example/x");
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer the-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        await client.SendAsync(request);

        var followUp = transport.Headers["https://elsewhere.example/x"];
        followUp.Should().NotContainKey("api-secret");
        followUp.Should().NotContainKey("Authorization");
        followUp.Should().ContainKey("Accept", "only credentials are dropped");
    }

    [Fact]
    public async Task KeepsCredentialHeaders_WhenARedirectStaysOnTheSameOrigin()
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/old"] = (HttpStatusCode.Found, "https://ns.example/new") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Get, "https://ns.example/old");
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");

        await client.SendAsync(request);

        transport.Headers["https://ns.example/new"].Should().ContainKey("api-secret");
    }

    [Fact]
    public async Task DropsAnUnknownCredentialHeader_WhenARedirectCrossesOrigin()
    {
        // The header list is an allowlist, not a list of known credential names: a connector added
        // later that authenticates with some header nobody enumerated must not leak it.
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/x"] = (HttpStatusCode.Found, "https://elsewhere.example/x") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Get, "https://ns.example/x");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "a-future-connectors-secret");
        request.Headers.TryAddWithoutValidation("X-Tenant-Token", "another-one");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        await client.SendAsync(request);

        var followUp = transport.Headers["https://elsewhere.example/x"];
        followUp.Should().NotContainKey("X-Api-Key");
        followUp.Should().NotContainKey("X-Tenant-Token");
        followUp.Should().ContainKey("Accept");
    }

    [Fact]
    public async Task KeepsACredentialContentHeader_WhenARedirectStaysOnTheSameOrigin()
    {
        // Same-origin is the ordinary trailing-slash or path-rewrite redirect, and stripping there
        // would break signed posts to a configured host.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://ns.example/push"] =
                    (HttpStatusCode.TemporaryRedirect, "https://ns.example/api/push"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Post, "https://ns.example/push")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Content.Headers.TryAddWithoutValidation("X-Nocturne-Signature", "the-shared-secret");

        await client.SendAsync(request);

        transport.ContentHeaders["https://ns.example/api/push"]
            .Should().ContainKey("X-Nocturne-Signature");
    }

    [Fact]
    public async Task Follows_AnHttpsToHttpDowngrade()
    {
        // HttpClient refuses a secure-to-insecure auto-redirect; this deliberately does not, because
        // plain http is an accepted connector configuration by design, so the downgrade grants
        // nothing configuring http directly would not. The hop is still address-checked.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://ns.example/x"] = (HttpStatusCode.Found, "http://ns.example/x"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var response = await client.GetAsync("https://ns.example/x");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://ns.example/x", "http://ns.example/x");
    }

    [Fact]
    public async Task Refuses_AnHttpsToHttpDowngradeOntoALinkLocalAddress()
    {
        // The permissiveness above is about the scheme only — the address check still applies, which
        // is what stops the downgrade being a way in.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://ns.example/x"] = (HttpStatusCode.Found, "http://169.254.169.254/"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.GetAsync("https://ns.example/x");

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*link-local*");
    }

    [Fact]
    public async Task Stops_AtTheHopCeiling()
    {
        // A redirect loop must terminate rather than spin, and must not be reported as success.
        var transport = new ScriptedHandler { RedirectEverythingTo = "https://loop.example/next" };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.GetAsync("https://loop.example/start");

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*redirects*");
        transport.Requested.Should().HaveCountLessThan(60,
            "the ceiling bounds the walk rather than letting it run indefinitely");
    }

    [Fact]
    public async Task PreservesTheBody_AcrossTwoConsecutive307s()
    {
        // A 307 clone shares the caller's HttpContent instance, and HttpRequestMessage.Dispose
        // disposes its Content — so disposing hop 1 after building hop 2 previously disposed the
        // body hop 2 was about to send, and could dispose the caller's own content after returning.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://a.example/1"] = (HttpStatusCode.TemporaryRedirect, "https://a.example/2"),
                ["https://a.example/2"] = (HttpStatusCode.TemporaryRedirect, "https://a.example/3"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var content = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["grant_type"] = "refresh_token" });
        var request = new HttpRequestMessage(HttpMethod.Post, "https://a.example/1") { Content = content };

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://a.example/1", "https://a.example/2", "https://a.example/3");
        transport.Bodies.Values.Should().AllBe("grant_type=refresh_token",
            "the body has to survive every hop, not be disposed with the previous request");
    }

    [Fact]
    public async Task DoesNotDisposeTheCallersContent()
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://a.example/1"] = (HttpStatusCode.TemporaryRedirect, "https://a.example/2") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var content = new StringContent("payload");
        var request = new HttpRequestMessage(HttpMethod.Post, "https://a.example/1") { Content = content };

        await client.SendAsync(request);

        // Readable after the call means the caller's content outlived our intermediate disposals.
        var act = async () => await content.ReadAsStringAsync();
        await act.Should().NotThrowAsync("the caller owns its content; we must not dispose it");
    }

    #endregion

    #region What a redirect carries

    private const string Body = """{"note":"body-text"}""";

    /// <summary>
    /// Hops that stay on the origin, an <c>http</c>-to-<c>https</c> redirect on the default ports of
    /// one host among them. A host and its punycode form are one host.
    /// </summary>
    public static TheoryData<string, string> HopsThatStayOnTheOrigin => new()
    {
        { "https://ns.example/push", "https://ns.example/api/push" },
        { "https://ns.example/push", "/api/push" },
        { "https://ns.example/push", "HTTPS://NS.EXAMPLE:443/api/push" },
        { "http://ns.example/push", "https://ns.example/push" },
        { "http://ns.example:80/push", "https://ns.example:443/push" },
        { "http://NS.example/push", "https://ns.EXAMPLE/api/push" },
        { "https://bücher.example/push", "https://xn--bcher-kva.example/api/push" },
        { "https://xn--bcher-kva.example/push", "https://bücher.example/api/push" },
        { "http://bücher.example/push", "https://xn--bcher-kva.example/push" },
    };

    /// <summary>
    /// Hops to another origin. The <c>http</c>-to-<c>https</c> redirect stays on the origin in that
    /// direction and on ports 80 and 443 alone. A name with a trailing dot is another host, as it is
    /// to a browser.
    /// </summary>
    public static TheoryData<string, string> HopsToAnotherOrigin => new()
    {
        { "https://ns.example/push", "https://elsewhere.example/push" },
        { "https://ns.example/push", "https://sub.ns.example/push" },
        { "https://ns.example/push", "https://ns.example:8443/push" },
        { "https://ns.example/push", "http://ns.example/push" },
        { "https://ns.example:8443/push", "http://ns.example:8080/push" },
        { "http://ns.example/push", "https://elsewhere.example/push" },
        { "http://ns.example:8080/push", "https://ns.example/push" },
        { "http://ns.example/push", "https://ns.example:8443/push" },
        { "http://ns.example:8080/push", "https://ns.example:8443/push" },
        { "http://192.168.1.50:1337/push", "http://192.168.1.50:8080/push" },
        { "https://ns.example/push", "https://ns.example./push" },
        { "http://ns.example/push", "https://ns.example./push" },
    };

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "POST")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "PUT")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "PATCH")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "DELETE")]
    [InlineData(HttpStatusCode.PermanentRedirect, "POST")]
    [InlineData(HttpStatusCode.PermanentRedirect, "PUT")]
    [InlineData(HttpStatusCode.PermanentRedirect, "PATCH")]
    [InlineData(HttpStatusCode.PermanentRedirect, "DELETE")]
    public async Task Refuses_ARedirectToAnotherOrigin_ForARequestWithABody(HttpStatusCode status, string method)
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://vendor.example/session"] = (status, "https://elsewhere.example/session") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.SendAsync(WithBody(new HttpMethod(method), "https://vendor.example/session"));

        await act.Should().ThrowAsync<OutboundRefusedException>();
        transport.Requested.Should().Equal("https://vendor.example/session");
        transport.Bodies.Keys.Should().Equal("https://vendor.example/session");
    }

    [Theory]
    [MemberData(nameof(HopsToAnotherOrigin))]
    public async Task AHopToAnotherOrigin_IsRefusedForARequestWithABody(string from, string to)
    {
        var first = new Uri(from).AbsoluteUri;
        var transport = new ScriptedHandler
        {
            Redirects = { [first] = (HttpStatusCode.TemporaryRedirect, to) },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.SendAsync(WithBody(HttpMethod.Post, from));

        await act.Should().ThrowAsync<OutboundRefusedException>();
        transport.Requested.Should().Equal(first);
    }

    [Theory]
    [MemberData(nameof(HopsToAnotherOrigin))]
    public async Task AHopToAnotherOrigin_CarriesOnlyTheHeadersAnyHostMaySee(string from, string to)
    {
        var first = new Uri(from).AbsoluteUri;
        var landed = new Uri(new Uri(from), to).AbsoluteUri;
        var transport = new ScriptedHandler
        {
            Redirects = { [first] = (HttpStatusCode.TemporaryRedirect, to) },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Get, from);
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer the-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal(first, landed);
        transport.Headers[landed].Should().NotContainKey("api-secret").And.NotContainKey("Authorization");
        transport.Headers[landed].Should().ContainKey("Accept");
    }

    [Theory]
    [MemberData(nameof(HopsThatStayOnTheOrigin))]
    public async Task AHopThatStaysOnTheOrigin_CarriesTheMethodBodyAndHeaders(string from, string to)
    {
        var first = new Uri(from).AbsoluteUri;
        var landed = new Uri(new Uri(from), to).AbsoluteUri;

        foreach (var status in new[] { HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect })
        {
            var transport = new ScriptedHandler { Redirects = { [first] = (status, to) } };
            var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

            var request = WithBody(HttpMethod.Put, from);
            request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer the-token");
            request.Content!.Headers.TryAddWithoutValidation("X-Content-Mark", "content-header-value");

            var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            transport.Requested.Should().Equal(first, landed);
            transport.Methods[landed].Should().Be("PUT");
            transport.Bodies[landed].Should().Be(Body);
            transport.ContentHeaders[landed].Should().ContainKey("Content-Type").And.ContainKey("X-Content-Mark");
            transport.Headers[landed].Should().ContainKey("api-secret").And.ContainKey("Authorization");
        }
    }

    [Theory]
    [MemberData(nameof(HopsThatStayOnTheOrigin))]
    public async Task AHopThatStaysOnTheOrigin_CarriesTheHeadersOfARead(string from, string to)
    {
        var first = new Uri(from).AbsoluteUri;
        var landed = new Uri(new Uri(from), to).AbsoluteUri;
        var transport = new ScriptedHandler
        {
            Redirects = { [first] = (HttpStatusCode.MovedPermanently, to) },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(HttpMethod.Get, from);
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal(first, landed);
        transport.Headers[landed].Should().ContainKey("api-secret");
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    public async Task Follows_ARedirectThatDropsTheBody_ToAnotherOrigin_AsAGet(HttpStatusCode status)
    {
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://vendor.example/session"] = (status, "https://elsewhere.example/landing") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = WithBody(HttpMethod.Post, "https://vendor.example/session");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer the-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://vendor.example/session", "https://elsewhere.example/landing");
        transport.Methods["https://elsewhere.example/landing"].Should().Be("GET");
        transport.Bodies.Should().NotContainKey("https://elsewhere.example/landing");
        transport.Headers["https://elsewhere.example/landing"].Should().NotContainKey("Authorization");
        transport.Headers["https://elsewhere.example/landing"].Should().ContainKey("Accept");
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "GET")]
    [InlineData(HttpStatusCode.PermanentRedirect, "GET")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "POST")]
    [InlineData(HttpStatusCode.PermanentRedirect, "DELETE")]
    public async Task Follows_ARedirectToAnotherOrigin_ForARequestWithoutABody(HttpStatusCode status, string method)
    {
        // A read, and a write that says everything in its address and headers: a SignalR negotiate
        // is a POST with no body.
        var transport = new ScriptedHandler
        {
            Redirects = { ["https://ns.example/x"] = (status, "https://elsewhere.example/x") },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = new HttpRequestMessage(new HttpMethod(method), "https://ns.example/x");
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal("https://ns.example/x", "https://elsewhere.example/x");
        transport.Methods["https://elsewhere.example/x"].Should().Be(method);
        transport.Bodies.Should().BeEmpty();
        transport.Headers["https://elsewhere.example/x"].Should().NotContainKey("api-secret");
        transport.Headers["https://elsewhere.example/x"].Should().ContainKey("Accept");
    }

    [Fact]
    public async Task TheRefusal_NamesBothOriginsAndNothingElseOfTheRequest()
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://ns.example/site-path/api/v1/treatments?mark=query-value"] = (
                    HttpStatusCode.TemporaryRedirect,
                    "https://location-user:location-word@elsewhere.example:8443/collect?copy=other-query"),
            },
        };
        var logger = new RecordingLogger();
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport, logger);

        var request = WithBody(HttpMethod.Post, "https://ns.example/site-path/api/v1/treatments?mark=query-value");
        request.Headers.TryAddWithoutValidation("X-Request-Mark", "header-value");
        request.Content!.Headers.TryAddWithoutValidation("X-Content-Mark", "content-header-value");

        var act = async () => await client.SendAsync(request);

        var refusal = (await act.Should().ThrowAsync<OutboundRefusedException>()).Which;
        refusal.IsFinal.Should().BeTrue();
        refusal.Message.Should().Be(
            "Refusing to follow a redirect from 'https://ns.example' to 'https://elsewhere.example:8443': " +
            "the POST request has a body, and a request with a body is not sent on to another origin. " +
            "If the site has moved, use its new address.");

        var logged = logger.Messages.Should().ContainSingle().Which;
        logged.Should().Contain("https://ns.example").And.Contain("https://elsewhere.example:8443");

        foreach (var said in new[] { refusal.ToString(), logged })
        {
            said.Should().NotContainAny(
                "body-text", "site-path", "query-value", "location-user", "location-word", "other-query",
                "header-value", "content-header-value");
        }
    }

    [Fact]
    public async Task Refuses_ARedirectToAnotherOrigin_AfterOneWithinTheOrigin()
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://vendor.example/session"] =
                    (HttpStatusCode.TemporaryRedirect, "https://vendor.example/v2/session"),
                ["https://vendor.example/v2/session"] =
                    (HttpStatusCode.PermanentRedirect, "https://elsewhere.example/session"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var content = new StringContent(Body, Encoding.UTF8, "application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, "https://vendor.example/session") { Content = content };

        var act = async () => await client.SendAsync(request);

        await act.Should().ThrowAsync<OutboundRefusedException>()
            .WithMessage("*'https://vendor.example' to 'https://elsewhere.example'*");
        transport.Requested.Should().Equal("https://vendor.example/session", "https://vendor.example/v2/session");

        var read = async () => await content.ReadAsStringAsync();
        (await read.Should().NotThrowAsync("the caller owns its content, refused or not")).Which.Should().Be(Body);
    }

    [Theory]
    [InlineData("https://elsewhere.example/push")]
    [InlineData("http://ns.example/push")]
    [InlineData("https://ns.example:8443/push")]
    public async Task Refuses_ARedirectToAnotherOrigin_AfterTheRedirectToHttps(string third)
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["http://ns.example/push"] = (HttpStatusCode.TemporaryRedirect, "https://ns.example/push"),
                ["https://ns.example/push"] = (HttpStatusCode.PermanentRedirect, third),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var request = WithBody(HttpMethod.Post, "http://ns.example/push");
        request.Headers.TryAddWithoutValidation("api-secret", "the-tenant-secret");

        var act = async () => await client.SendAsync(request);

        await act.Should().ThrowAsync<OutboundRefusedException>()
            .WithMessage($"*'https://ns.example' to '{new Uri(third).GetLeftPart(UriPartial.Authority)}'*");
        transport.Requested.Should().Equal("http://ns.example/push", "https://ns.example/push");
        transport.Bodies["https://ns.example/push"].Should().Be(Body);
        transport.Headers["https://ns.example/push"].Should().ContainKey("api-secret");
    }

    [Fact]
    public async Task Refuses_ARedirectToAnotherOrigin_ThatWouldComeBack()
    {
        // The body does not travel through another origin on its way back to the first.
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://vendor.example/session"] =
                    (HttpStatusCode.TemporaryRedirect, "https://elsewhere.example/session"),
                ["https://elsewhere.example/session"] =
                    (HttpStatusCode.TemporaryRedirect, "https://vendor.example/v2/session"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var act = async () => await client.SendAsync(WithBody(HttpMethod.Post, "https://vendor.example/session"));

        await act.Should().ThrowAsync<OutboundRefusedException>();
        transport.Requested.Should().Equal("https://vendor.example/session");
    }

    [Fact]
    public async Task Follows_AChainToAnotherOrigin_OnceARedirectHasDroppedTheBody()
    {
        var transport = new ScriptedHandler
        {
            Redirects =
            {
                ["https://vendor.example/session"] = (HttpStatusCode.SeeOther, "https://vendor.example/done"),
                ["https://vendor.example/done"] =
                    (HttpStatusCode.TemporaryRedirect, "https://elsewhere.example/done"),
            },
        };
        var client = BuildClient(ResolvesTo("93.184.216.34"), transport);

        var response = await client.SendAsync(WithBody(HttpMethod.Post, "https://vendor.example/session"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Requested.Should().Equal(
            "https://vendor.example/session", "https://vendor.example/done", "https://elsewhere.example/done");
        transport.Methods["https://elsewhere.example/done"].Should().Be("GET");
        transport.Bodies.Keys.Should().Equal("https://vendor.example/session");
    }

    private static HttpRequestMessage WithBody(HttpMethod method, string url) =>
        new(method, url) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };

    #endregion

    private static HttpClient BuildClient(
        OutboundDestination.AddressResolver resolver, out Func<bool> reachedTransport)
    {
        var transport = new ScriptedHandler();
        reachedTransport = () => transport.Requested.Count > 0;

        var guard = new LinkLocalGuardHandler(NullLogger<LinkLocalGuardHandler>.Instance, resolver)
        {
            InnerHandler = transport,
        };

        return new HttpClient(guard);
    }

    /// <summary>
    /// The guard under an <see cref="HttpMessageInvoker"/>, as
    /// <see cref="System.Net.WebSockets.ClientWebSocket"/> sends its handshake through it.
    /// </summary>
    private static HttpMessageInvoker BuildInvoker(
        OutboundDestination.AddressResolver resolver, out Func<bool> reachedTransport)
    {
        var transport = new ScriptedHandler();
        reachedTransport = () => transport.Requested.Count > 0;

        return new HttpMessageInvoker(new LinkLocalGuardHandler(NullLogger<LinkLocalGuardHandler>.Instance, resolver)
        {
            InnerHandler = transport,
        });
    }

    private static HttpClient BuildClient(
        OutboundDestination.AddressResolver resolver,
        ScriptedHandler transport,
        ILogger<LinkLocalGuardHandler>? logger = null)
    {
        var guard = new LinkLocalGuardHandler(logger ?? NullLogger<LinkLocalGuardHandler>.Instance, resolver)
        {
            InnerHandler = transport,
        };

        return new HttpClient(guard);
    }

    private sealed class RecordingLogger : ILogger<LinkLocalGuardHandler>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    /// <summary>
    /// Records every URI it is asked for, and answers a redirect for the ones scripted to.
    /// </summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode Status, string Location)> Redirects { get; } = [];

        /// <summary>Answers every URI with a redirect, for exercising the hop ceiling.</summary>
        public string? RedirectEverythingTo { get; init; }

        public List<string> Requested { get; } = [];

        /// <summary>For each hop, whether it carried the permit the pinned transport reads.</summary>
        public List<bool> Permitted { get; } = [];

        public Dictionary<string, string> Methods { get; } = [];

        public Dictionary<string, Dictionary<string, string>> Headers { get; } = [];

        /// <summary>
        /// Content headers per hop, captured separately because they ride on the
        /// <see cref="HttpContent"/> instance rather than the request.
        /// </summary>
        public Dictionary<string, Dictionary<string, string>> ContentHeaders { get; } = [];

        /// <summary>Body as read off the wire per hop, so a disposed body shows up as a failure.</summary>
        public Dictionary<string, string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            Requested.Add(uri);
            Permitted.Add(request.Options.TryGetValue(PrivateAddressPermit.RequestOption, out var permitted) && permitted);
            Methods[uri] = request.Method.Method;
            Headers[uri] = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));

            if (request.Content is not null)
            {
                ContentHeaders[uri] = request.Content.Headers
                    .ToDictionary(h => h.Key, h => string.Join(",", h.Value));
                Bodies[uri] = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            if (RedirectEverythingTo is { } always)
            {
                var looping = new HttpResponseMessage(HttpStatusCode.Found);
                looping.Headers.TryAddWithoutValidation("Location", always);
                return looping;
            }

            if (Redirects.TryGetValue(uri, out var redirect))
            {
                var response = new HttpResponseMessage(redirect.Status);
                response.Headers.TryAddWithoutValidation("Location", redirect.Location);
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
