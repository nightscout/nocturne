using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services.ResponseCapture;

public class ResponseCaptureHandlerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private const string Connector = "capturepump";
    private const string Body = """{"sg":143,"datetime":"2026-12-01T10:15:00Z","access_token":"eyJ.secret","owner":"pat@example.com"}""";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
    private readonly ConnectorResponseCaptureStore _store;
    private readonly HttpClient _client;

    public ResponseCaptureHandlerTests()
    {
        _store = new ConnectorResponseCaptureStore(_clock);
        _client = new HttpClient(new ResponseCaptureHandler(_store) { InnerHandler = new Upstream() });
    }

    private static CaptureConfiguration Configuration => new()
    {
        Username = "pat@example.com",
        Password = "hunter2",
        Region = "EU",
    };

    [Fact]
    public async Task Nothing_is_captured_in_a_sync_whose_connector_is_not_armed()
    {
        using (ConnectorCall.Enter(Tenant, Configuration))
            await _client.GetStringAsync("https://upstream.example/data");

        _store.List(Tenant, Connector).Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_captured_outside_a_sync_even_when_armed()
    {
        _store.Arm(Tenant, Connector, 5, _clock.GetUtcNow().AddHours(1));

        await _client.GetStringAsync("https://upstream.example/data");

        _store.List(Tenant, Connector).Should().BeEmpty();
        _store.GetArm(Tenant, Connector)!.RemainingResponses.Should().Be(5);
    }

    [Fact]
    public async Task An_armed_sync_keeps_a_redacted_copy_and_the_connector_still_reads_the_whole_body()
    {
        _store.Arm(Tenant, Connector, 5, _clock.GetUtcNow().AddHours(1));

        string read;
        using (ConnectorCall.Enter(Tenant, Configuration))
            read = await _client.GetStringAsync("https://upstream.example/data?from=2026-12-01&password=hunter2");

        read.Should().Be(Body);
        var capture = _store.List(Tenant, Connector).Should().ContainSingle().Subject;
        capture.Method.Should().Be("GET");
        capture.Status.Should().Be(200);
        capture.ContentType.Should().Be("application/json");
        capture.CapturedAt.Should().Be(_clock.GetUtcNow());
        capture.Url.Should().Contain("from=2026-12-01").And.NotContain("hunter2");
        capture.Body.Should().Contain("143").And.Contain("2026-12-01T10:15:00Z")
            .And.NotContain("eyJ.secret").And.NotContain("pat@example.com");
    }

    [Fact]
    public async Task A_streamed_body_is_captured_and_still_read_in_full_by_the_connector()
    {
        _store.Arm(Tenant, Connector, 5, _clock.GetUtcNow().AddHours(1));
        using var client = new HttpClient(new ResponseCaptureHandler(_store)
        {
            InnerHandler = new Upstream(() => new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes(Body)))),
        });

        string read;
        using (ConnectorCall.Enter(Tenant, Configuration))
            read = await client.GetStringAsync("https://upstream.example/data");

        read.Should().Be(Body);
        _store.List(Tenant, Connector).Should().ContainSingle().Which.Body.Should().Contain("143");
    }

    [Fact]
    public async Task A_binary_body_is_counted_not_kept()
    {
        _store.Arm(Tenant, Connector, 5, _clock.GetUtcNow().AddHours(1));
        using var client = new HttpClient(new ResponseCaptureHandler(_store)
        {
            InnerHandler = new Upstream(() => new ByteArrayContent([1, 2, 3]) { Headers = { { "Content-Type", "image/png" } } }),
        });

        using (ConnectorCall.Enter(Tenant, Configuration))
            await client.GetByteArrayAsync("https://upstream.example/avatar");

        _store.List(Tenant, Connector).Should().ContainSingle().Which.Body.Should().Be("[3 bytes of image/png, not kept]");
    }

    [Fact]
    public async Task An_armed_sync_disarms_after_its_count_of_responses()
    {
        _store.Arm(Tenant, Connector, 2, _clock.GetUtcNow().AddHours(1));

        using (ConnectorCall.Enter(Tenant, Configuration))
        {
            for (var i = 0; i < 4; i++)
                await _client.GetStringAsync($"https://upstream.example/data/{i}");
        }

        _store.List(Tenant, Connector).Select(c => c.Url).Should().Equal(
            "https://upstream.example/data/0", "https://upstream.example/data/1");
        _store.GetArm(Tenant, Connector).Should().BeNull();
    }

    [Fact]
    public async Task An_armed_sync_stops_capturing_at_the_deadline()
    {
        _store.Arm(Tenant, Connector, 10, _clock.GetUtcNow().AddMinutes(10));

        using (ConnectorCall.Enter(Tenant, Configuration))
        {
            await _client.GetStringAsync("https://upstream.example/before");
            _clock.Advance(TimeSpan.FromMinutes(10));
            await _client.GetStringAsync("https://upstream.example/after");
        }

        _store.List(Tenant, Connector).Should().ContainSingle().Which.Url.Should().EndWith("/before");
    }

    [Fact]
    public async Task Another_tenants_sync_of_the_same_connector_is_not_captured()
    {
        _store.Arm(Tenant, Connector, 5, _clock.GetUtcNow().AddHours(1));

        using (ConnectorCall.Enter(Guid.NewGuid(), Configuration))
            await _client.GetStringAsync("https://upstream.example/data");

        _store.GetArm(Tenant, Connector)!.RemainingResponses.Should().Be(5);
    }

    [Fact]
    public void A_call_names_the_registered_connector_and_the_accounts_identity_and_secrets()
    {
        using (ConnectorCall.Enter(Tenant, Configuration))
        {
            var call = ConnectorCall.Current!;
            call.TenantId.Should().Be(Tenant);
            call.ConnectorId.Should().Be(Connector);
            call.AccountValues.Should().BeEquivalentTo("pat@example.com", "hunter2");
        }

        ConnectorCall.Current.Should().BeNull();
    }

    [Fact]
    public void No_call_is_entered_without_a_tenant()
    {
        using (ConnectorCall.Enter(Guid.Empty, Configuration))
            ConnectorCall.Current.Should().BeNull();
    }

    [ConnectorRegistration("CapturePump", "capture-service", "CAPTURE", "ConnectSource.Nightscout")]
    private sealed class CaptureConfiguration : BaseConnectorConfiguration
    {
        [ConnectorProperty(ConnectorPropertyKey.Username)]
        public string Username { get; init; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.Password, Secret = true)]
        public string Password { get; init; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.Region)]
        public string Region { get; init; } = string.Empty;
    }

    private sealed class Upstream(Func<HttpContent>? content = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content?.Invoke() ?? new StringContent(Body, Encoding.UTF8, "application/json"),
                Headers = { { "Set-Cookie", "sid=abc" } },
            });
    }

    /// <summary>A body that can be read once, front to back, as a socket delivers it.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }
}
