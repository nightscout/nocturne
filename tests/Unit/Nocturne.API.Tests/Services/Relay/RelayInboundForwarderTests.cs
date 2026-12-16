using System.Buffers.Text;
using System.Net;
using System.Text;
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
    private const string User = "123456789012345678";

    private readonly Bot _bot = new();
    private readonly RelayChat _chat;

    public RelayInboundForwarderTests() =>
        _chat = new RelayChat(new RelayConnectionState(_time), _time, NullLogger<RelayChat>.Instance);

    private RelayInboundForwarder Forwarder(string? webUrl = "http://web:3000") =>
        new(
            _chat,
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
        proof.UserId.Should().Be(User);
        proof.Proof.Should().Be(Proof(User, RelayRig.Start + TimeSpan.FromMinutes(15)));
        proof.ExpiresAt.Should().Be(RelayRig.Start + RelayInboundForwarder.ProofKeptFor);
    }

    [Fact]
    public async Task AProofThatExpiresSoonerIsKeptOnlyUntilItExpires()
    {
        var expires = RelayRig.Start + TimeSpan.FromMinutes(3);

        await Forwarder().ForwardAsync(Frame(Proof(User, expires)), CancellationToken.None);

        _store.Proofs.Should().ContainSingle().Which.ExpiresAt.Should().Be(expires);
    }

    [Theory]
    [InlineData("999999999999999999", 15)]
    [InlineData(User, 0)]
    [InlineData(User, -1)]
    public async Task AProofForAnotherPersonOrThatHasExpiredIsNotKept(string subject, int minutes)
    {
        await Forwarder().ForwardAsync(Frame(Proof(subject, RelayRig.Start + TimeSpan.FromMinutes(minutes))), CancellationToken.None);

        _store.Proofs.Should().BeEmpty();
        _bot.Requests.Should().ContainSingle("the command still reaches the bot");
    }

    [Fact]
    public async Task AProofThatDoesNotDecodeIsNotKept()
    {
        await Forwarder().ForwardAsync(Frame("eyJ.proof.sig"), CancellationToken.None);

        _store.Proofs.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailureOfAnyKindLeavesTheForwarderRunning()
    {
        _store.FailNextSave = new InvalidOperationException("not a store failure");
        var forwarder = Forwarder();
        await forwarder.StartAsync(CancellationToken.None);
        try
        {
            IRelayChatSink sink = _chat;
            sink.Inbound(Frame(withProof: true));
            sink.Inbound(Frame(withProof: false));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (_bot.Requests.Count < 1)
                await Task.Delay(10, timeout.Token);
            forwarder.ExecuteTask!.IsFaulted.Should().BeFalse();
            forwarder.ExecuteTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await forwarder.StopAsync(CancellationToken.None);
        }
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

    private static JsonElement Frame(bool withProof) =>
        Frame(withProof ? Proof(User, RelayRig.Start + TimeSpan.FromMinutes(15)) : null);

    /// <summary>A proof as the relay shapes it; its signature is the relay's to check, so none is made here.</summary>
    private static string Proof(string subject, DateTimeOffset expires)
    {
        static string Part(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        return Part("""{"alg":"ES256","typ":"nocturne-relay-link+jwt","kid":"relay-1"}""")
            + "." + Part($$"""{"iss":"https://relay.test","aud":"instance","sub":"{{subject}}","purpose":"link","exp":{{expires.ToUnixTimeSeconds()}}}""")
            + ".c2ln";
    }

    private static JsonElement Frame(string? linkProof)
    {
        var proof = linkProof is null ? "" : $$""","link_proof":"{{linkProof}}" """;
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
