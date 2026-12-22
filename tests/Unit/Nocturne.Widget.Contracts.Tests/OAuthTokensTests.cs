using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Tests.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

[Trait("Category", "Unit")]
public class OAuthTokensTests
{
    private const string Issuer = "https://one.example";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeStore _store = new();
    private readonly FakeServer _server = new();
    private readonly RecordingLogger _log = new();
    private readonly OAuthTokens _tokens;
    private int _ended;

    public OAuthTokensTests()
    {
        _tokens = new OAuthTokens(_store, new HttpClient(_server), _clock, _log);
        _tokens.Ended += () => Interlocked.Increment(ref _ended);
        _store.Stored = Credentials("1", TimeSpan.FromMinutes(-1));
    }

    [Fact]
    public async Task A_token_that_has_not_expired_is_used_without_a_request()
    {
        _store.Stored = Credentials("1", TimeSpan.FromMinutes(5));

        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-1");

        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task No_one_signed_in_is_null()
    {
        _store.Stored = null;

        (await _tokens.GetValidAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task Callers_that_come_during_a_refresh_share_it()
    {
        var answer = _server.HoldNext();
        var callers = Enumerable.Range(0, 5).Select(_ => _tokens.GetValidAsync(default)).ToList();
        await _server.UntilAskedAsync(1);

        answer.SetResult(Tokens("2"));

        (await Task.WhenAll(callers)).Should().OnlyContain(c => c!.AccessToken == "access-2");
        _server.Requests.Should().ContainSingle().Which.Body.Should().Contain("refresh_token=refresh-1");
        _store.Stored!.RefreshToken.Should().Be("refresh-2");
        _store.Stored!.ExpiresAt.Should().Be(_clock.GetUtcNow().AddHours(1));
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_end_the_refresh_for_the_others()
    {
        var answer = _server.HoldNext();
        using var impatient = new CancellationTokenSource();
        var first = _tokens.GetValidAsync(impatient.Token);
        await _server.UntilAskedAsync(1);
        var second = _tokens.GetValidAsync(default);

        await impatient.CancelAsync();
        await first.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        answer.SetResult(Tokens("2"));

        (await second)!.AccessToken.Should().Be("access-2");
        _store.Stored!.RefreshToken.Should().Be("refresh-2");
    }

    [Fact]
    public async Task Tokens_that_cannot_be_saved_are_used_and_saved_later()
    {
        _store.SaveFails = true;
        _server.Answer = _ => Tokens("2");

        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-2");
        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-2");
        _server.Requests.Should().ContainSingle();
        _store.Stored!.RefreshToken.Should().Be("refresh-1");

        _clock.Advance(TimeSpan.FromHours(2));
        _server.Answer = _ => Tokens("3");
        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-3");
        _server.Requests.Last().Body.Should().Contain("refresh_token=refresh-2");
        _log.Warnings.Where(w => w.Contains("could not be saved")).Should().ContainSingle();

        _store.SaveFails = false;
        await _tokens.GetAsync();
        _store.Stored!.RefreshToken.Should().Be("refresh-3");
        _ended.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_client")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_grant")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_client")]
    public async Task The_servers_own_refusal_ends_the_session_and_is_logged(HttpStatusCode status, string error)
    {
        _server.Answer = _ => Response(status, JsonSerializer.Serialize(new { error }));

        (await _tokens.GetValidAsync(default)).Should().BeNull();

        _store.Stored.Should().BeNull();
        _ended.Should().Be(1);
        _log.Warnings.Should().ContainSingle().Which.Should().Contain(error);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "<html>Sign in to the proxy</html>")]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.Unauthorized, "{}")]
    [InlineData(HttpStatusCode.Unauthorized, "[]")]
    [InlineData(HttpStatusCode.BadRequest, "<html>Bad request</html>")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_request"}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":"invalid_grant"}""")]
    [InlineData(HttpStatusCode.OK, "<html>Sign in to the network</html>")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task Any_other_answer_keeps_the_session_and_is_tried_again(HttpStatusCode status, string body)
    {
        _server.Answer = _ => Response(status, body);
        await _tokens.Invoking(t => t.GetValidAsync(default)).Should().ThrowAsync<InvalidOperationException>();
        await _tokens.Invoking(t => t.GetValidAsync(default)).Should().ThrowAsync<InvalidOperationException>();

        _store.Stored!.RefreshToken.Should().Be("refresh-1");
        _ended.Should().Be(0);
        _log.Warnings.Should().ContainSingle();

        _server.Answer = _ => Tokens("2");
        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-2");
        _log.Warnings.Should().HaveCount(2).And.Contain(w => w.Contains("refreshed again"));
        _log.All.Should().NotContain(line => line.Contains("access-") || line.Contains("refresh-"));
    }

    [Fact]
    public async Task A_refresh_that_fails_leaves_a_token_that_is_still_valid_in_use()
    {
        _store.Stored = Credentials("1", TimeSpan.FromSeconds(30));
        _server.Answer = _ => Response(HttpStatusCode.BadGateway, "");

        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-1");
    }

    [Fact]
    public async Task A_refresh_that_is_never_answered_is_given_up()
    {
        _server.HoldNext();
        var hung = _tokens.GetValidAsync(default);
        await _server.UntilAskedAsync(1);

        await Eventually.UntilAsync(
            "the refresh to be given up", () => hung.IsCompleted, eachStep: () => _clock.Advance(TimeSpan.FromSeconds(1)));
        await hung.Invoking(t => t).Should().ThrowAsync<InvalidOperationException>();

        _server.Answer = _ => Tokens("2");
        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-2");
    }

    [Fact]
    public async Task An_expired_session_that_cannot_be_refreshed_ends()
    {
        _store.Stored = Credentials("1", TimeSpan.FromMinutes(-1)) with { RefreshToken = "" };

        (await _tokens.GetValidAsync(default)).Should().BeNull();

        _ended.Should().Be(1);
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_out_does_not_wait_for_a_refresh_and_its_late_tokens_are_not_saved()
    {
        var answer = _server.HoldNext();
        var refreshing = _tokens.GetValidAsync(default);
        await _server.UntilAskedAsync(1);

        await _tokens.SignOutAsync();
        answer.SetResult(Tokens("2"));

        await refreshing.Invoking(t => t).Should().ThrowAsync<InvalidOperationException>();
        (await _tokens.GetAsync()).Should().BeNull();
        _store.Stored.Should().BeNull();
        _ended.Should().Be(1);
        var revoke = _server.Requests.Last();
        revoke.Url.Should().Be($"{Issuer}/api/oauth/revoke");
        revoke.Body.Should().Contain("token=refresh-1");
    }

    [Fact]
    public async Task A_sign_out_forgets_tokens_that_were_not_saved_and_revokes_them()
    {
        _store.SaveFails = true;
        _server.Answer = _ => Tokens("2");
        await _tokens.GetValidAsync(default);
        _store.SaveFails = false;

        await _tokens.SignOutAsync();

        (await _tokens.GetAsync()).Should().BeNull();
        _store.Stored.Should().BeNull();
        _server.Requests.Last().Body.Should().Contain("token=refresh-2");
    }

    [Fact]
    public async Task A_sign_out_succeeds_when_the_server_cannot_be_reached()
    {
        _server.Answer = _ => throw new HttpRequestException("The server is down");

        await _tokens.SignOutAsync();

        _store.Stored.Should().BeNull();
        _ended.Should().Be(1);
    }

    [Fact]
    public async Task A_new_sign_in_is_not_replaced_by_the_refresh_it_interrupts()
    {
        var answer = _server.HoldNext();
        var refreshing = _tokens.GetValidAsync(default);
        await _server.UntilAskedAsync(1);

        await _tokens.SaveAsync(Credentials("9", TimeSpan.FromHours(1)) with { ApiUrl = "https://two.example" });
        answer.SetResult(Tokens("2"));
        await refreshing.Invoking(t => t).Should().ThrowAsync<InvalidOperationException>();

        (await _tokens.GetValidAsync(default))!.AccessToken.Should().Be("access-9");
        _store.Stored!.ApiUrl.Should().Be("https://two.example");
    }

    [Fact]
    public async Task A_request_answered_401_is_sent_once_more_with_a_new_token()
    {
        _store.Stored = Credentials("1", TimeSpan.FromHours(1));
        _server.Answer = request => request.Url.EndsWith("/token", StringComparison.Ordinal) ? Tokens("2")
            : request.Token == "access-2" ? Response(HttpStatusCode.OK, "body")
            : Response(HttpStatusCode.Unauthorized, "");

        using var response = await _tokens.GetAsync("/api/v4/summary", default);

        (await response.Content.ReadAsStringAsync()).Should().Be("body");
        _server.Requests.Select(r => r.Url).Should().Equal(
            $"{Issuer}/api/v4/summary", $"{Issuer}/api/oauth/token", $"{Issuer}/api/v4/summary");
    }

    [Fact]
    public async Task A_second_401_is_returned_and_causes_no_more_requests()
    {
        _store.Stored = Credentials("1", TimeSpan.FromHours(1));
        _server.Answer = request => request.Url.EndsWith("/token", StringComparison.Ordinal)
            ? Tokens("2")
            : Response(HttpStatusCode.Unauthorized, "");

        using var response = await _tokens.GetAsync("/api/v4/summary", default);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _server.Requests.Should().HaveCount(3);
        _ended.Should().Be(0);
    }

    private NocturneCredentials Credentials(string version, TimeSpan validFor) => new()
    {
        ApiUrl = Issuer,
        ClientId = "client",
        AccessToken = $"access-{version}",
        RefreshToken = $"refresh-{version}",
        ExpiresAt = _clock.GetUtcNow() + validFor,
        Scopes = [],
    };

    private static HttpResponseMessage Tokens(string version) => Response(
        HttpStatusCode.OK,
        JsonSerializer.Serialize(new
        {
            access_token = $"access-{version}",
            refresh_token = $"refresh-{version}",
            expires_in = 3600,
        }));

    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed record Request(string Url, string Body, string? Token);

    private sealed class FakeServer : HttpMessageHandler
    {
        private TaskCompletionSource<HttpResponseMessage>? _held;

        public ConcurrentQueue<Request> Requests { get; } = new();

        public Func<Request, HttpResponseMessage> Answer { get; set; } = _ => Response(HttpStatusCode.OK, "");

        /// <summary>The next request waits for this answer, and does not see a cancellation.</summary>
        public TaskCompletionSource<HttpResponseMessage> HoldNext() =>
            _held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task UntilAskedAsync(int count) =>
            Eventually.UntilAsync($"{count} requests", () => Requests.Count >= count);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage message, CancellationToken cancellationToken)
        {
            var body = message.Content is { } content ? await content.ReadAsStringAsync(CancellationToken.None) : "";
            var request = new Request(message.RequestUri!.ToString(), body, message.Headers.Authorization?.Parameter);
            var held = Interlocked.Exchange(ref _held, null);
            Requests.Enqueue(request);
            return held is null ? Answer(request) : await held.Task;
        }
    }

    private sealed class FakeStore : ICredentialStore
    {
        public NocturneCredentials? Stored { get; set; }

        public bool SaveFails { get; set; }

        public Task<NocturneCredentials?> GetCredentialsAsync() => Task.FromResult(Stored);

        public Task SaveCredentialsAsync(NocturneCredentials credentials)
        {
            if (SaveFails)
                throw new InvalidOperationException("The credential could not be written");
            Stored = credentials;
            return Task.CompletedTask;
        }

        public Task DeleteCredentialsAsync()
        {
            Stored = null;
            return Task.CompletedTask;
        }

        public Task<bool> HasCredentialsAsync() => Task.FromResult(Stored is not null);

        public Task SaveDeviceAuthStateAsync(DeviceAuthorizationState state) => throw new NotSupportedException();

        public Task<DeviceAuthorizationState?> GetDeviceAuthStateAsync() => throw new NotSupportedException();

        public Task ClearDeviceAuthStateAsync() => throw new NotSupportedException();
    }
}
