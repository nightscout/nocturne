using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Inbound frames (wire protocol v1.4 section 2) handed to the bot in the web app, with the link
/// proof kept here and never passed on.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayInboundForwarderTests
{
    private const string InstanceKey = "an-instance-key-of-at-least-thirty-two-chars";

    private readonly FakeTimeProvider _time = new(RelayRig.Start);
    private readonly InMemoryRelayDiscordStore _store = new();
    private readonly Bot _bot = new();

    private RelayInboundForwarder Forwarder(string? webUrl = "http://web:3000") =>
        new(
            new RelayChat(_time, NullLogger<RelayChat>.Instance),
            _store,
            _bot,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WEB_URL"] = webUrl,
                [ServiceNames.ConfigKeys.InstanceKey] = InstanceKey,
            }).Build(),
            _time,
            NullLogger<RelayInboundForwarder>.Instance);

    [Fact]
    public async Task ACommandGoesToTheBotWithTheInstanceKeyAndWithoutTheProof()
    {
        await Forwarder().ForwardAsync(Frame(withProof: true), CancellationToken.None);

        var request = _bot.Requests.Should().ContainSingle().Subject;
        request.Uri.Should().Be("http://web:3000/api/v4/bot/relay/inbound");
        request.Headers[ServiceNames.Headers.InstanceKey].Should().NotBeNullOrEmpty().And.NotBe(InstanceKey);
        request.Headers[ServiceNames.Headers.InstanceService].Should().Be(ServiceNames.NocturneApi);
        var body = JsonNode.Parse(request.Body)!.AsObject();
        body.Select(p => p.Key).Should().BeEquivalentTo(["id", "platform", "interaction", "kind", "user", "channel", "command"]);
        body["interaction"]!.GetValue<string>().Should().Be("ref-1");
    }

    [Fact]
    public async Task TheProofIsKeptForItsUser()
    {
        await Forwarder().ForwardAsync(Frame(withProof: true), CancellationToken.None);

        var proof = _store.Proofs.Should().ContainSingle().Subject;
        proof.UserId.Should().Be("123456789012345678");
        proof.Proof.Should().Be("eyJ.proof.sig");
        proof.ExpiresAt.Should().Be(RelayRig.Start + RelayInboundForwarder.ProofKeptFor);
    }

    [Fact]
    public async Task AFrameWithoutAProofKeepsNone()
    {
        await Forwarder().ForwardAsync(Frame(withProof: false), CancellationToken.None);

        _store.Proofs.Should().BeEmpty();
        _bot.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"type":"inbound","platform":"telegram","interaction":"r","kind":"command","user":{"id":"1"},"channel":{"id":"2"}}""")]
    [InlineData("""{"type":"inbound","platform":"discord","interaction":"r","kind":"modal","user":{"id":"1"},"channel":{"id":"2"}}""")]
    [InlineData("""{"type":"inbound","platform":"discord","interaction":"r","kind":"command","user":{"id":"dana"},"channel":{"id":"2"}}""")]
    [InlineData("""{"type":"inbound","platform":"discord","kind":"command","user":{"id":"1"},"channel":{"id":"2"}}""")]
    [InlineData("""{"type":"inbound","platform":"discord","interaction":"r","kind":"command","user":{"id":"1"}}""")]
    public async Task AFrameThisInstanceCannotReadGoesNowhere(string frame)
    {
        await Forwarder().ForwardAsync(JsonDocument.Parse(frame).RootElement.Clone(), CancellationToken.None);

        _bot.Requests.Should().BeEmpty();
        _store.Proofs.Should().BeEmpty();
    }

    [Fact]
    public async Task ABotThatCannotBeReachedIsLoggedAndTheNextFrameStillGoes()
    {
        _bot.Fail = true;
        var forwarder = Forwarder();
        await forwarder.ForwardAsync(Frame(withProof: true), CancellationToken.None);

        _bot.Fail = false;
        await forwarder.ForwardAsync(Frame(withProof: false), CancellationToken.None);

        _bot.Requests.Should().HaveCount(2);
        _store.Proofs.Should().ContainSingle("the proof is kept before the frame goes");
    }

    [Fact]
    public async Task WithoutTheWebAppsAddressNothingIsSent()
    {
        await Forwarder(webUrl: null).ForwardAsync(Frame(withProof: false), CancellationToken.None);

        _bot.Requests.Should().BeEmpty();
    }

    private static JsonElement Frame(bool withProof)
    {
        var proof = withProof ? ""","link_proof":"eyJ.proof.sig" """ : "";
        return JsonDocument.Parse($$$"""
            {"type":"inbound","id":"in-1","platform":"discord","interaction":"ref-1","kind":"command",
             "user":{"id":"123456789012345678","username":"dana","global_name":null},
             "channel":{"id":"5","guild_id":null,"dm":true},
             "command":{"name":"connect","options":{}}{{{proof}}}}
            """).RootElement.Clone();
    }

    private sealed record Sent(string Uri, Dictionary<string, string> Headers, string Body);

    private sealed class Bot : HttpMessageHandler, IHttpClientFactory
    {
        public List<Sent> Requests { get; } = [];

        public bool Fail { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(
                request.RequestUri!.ToString(),
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)),
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            if (Fail)
                throw new HttpRequestException("The web app cannot be reached.");
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
