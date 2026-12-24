using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.GoogleHealth.Services;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

public class GoogleHealthOAuthClientTests
{
    [Theory]
    [InlineData("invalid_client", "invalid_client_credentials")]
    [InlineData("redirect_uri_mismatch", "invalid_callback")]
    [InlineData("invalid_scope", "oauth_scope_configuration")]
    [InlineData("invalid_grant", "expired_signin")]
    [InlineData("access_denied", "permission_denied")]
    [InlineData("invalid_request", "oauth_request_invalid")]
    [InlineData("server_error", "google_unavailable")]
    [InlineData("something_new", "google_unavailable")]
    public async Task Maps_exchange_errors_to_actionable_codes(string providerError, string expected)
    {
        var client = CreateClient(JsonSerializer.Serialize(new
        {
            error = providerError,
            error_description = "do not expose"
        }));

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(
            () => client.ExchangeAuthorizationCodeAsync([], default));

        Assert.Equal(expected, exception.Message);
        Assert.Equal("authorization_code", exception.Stage);
        Assert.DoesNotContain("expose", exception.Message);
    }

    [Fact]
    public async Task Invalid_refresh_grant_requires_reconnection()
    {
        var client = CreateClient("{\"error\":\"invalid_grant\"}");

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(
            () => client.RefreshAccessTokenAsync([], default));

        Assert.Equal("reconnect_required", exception.Message);
        Assert.Equal("token_refresh", exception.Stage);
    }

    [Fact]
    public async Task Retry_after_date_is_measured_from_the_clock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var client = new GoogleHealthOAuthClient(new HttpClient(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(string.Empty)
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                clock.GetUtcNow().AddSeconds(90));
            return response;
        })), clock);

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(
            () => client.AccountKeyAsync("access-token", default));

        Assert.Equal(TimeSpan.FromSeconds(90), exception.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "reconnect_required")]
    [InlineData(HttpStatusCode.Forbidden, "reconnect_required")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.RequestTimeout, "google_unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "google_unavailable")]
    [InlineData(HttpStatusCode.BadGateway, "google_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "google_unavailable")]
    [InlineData(HttpStatusCode.GatewayTimeout, "google_unavailable")]
    public async Task Account_identity_distinguishes_invalid_credentials_from_retryable_failures(
        HttpStatusCode status, string expected)
    {
        var retryAfter = TimeSpan.FromSeconds(45);
        var client = new GoogleHealthOAuthClient(new HttpClient(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("sensitive-provider-text")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
            return response;
        })), timeProvider: TimeProvider.System);

        var exception = await Assert.ThrowsAsync<GoogleHealthException>(
            () => client.AccountKeyAsync("access-token", default));

        Assert.Equal(expected, exception.Message);
        Assert.Equal("account_identity", exception.Stage);
        Assert.Equal((int)status, exception.ProviderStatus);
        Assert.Equal(retryAfter, exception.RetryAfter);
        Assert.Null(exception.InnerException);
    }

    public static IEnumerable<object[]> MalformedSuccessResponses() =>
        from stage in new[] { "authorization_code", "token_refresh", "account_identity" }
        from body in new[] { "{sensitive-provider-text", "null", "[]", "42", "true", "\"secret\"" }
        select new object[] { stage, body };

    [Theory]
    [MemberData(nameof(MalformedSuccessResponses))]
    public async Task Malformed_success_responses_return_safe_domain_errors(string stage, string body)
    {
        var client = CreateClient(body, HttpStatusCode.OK);
        var exception = await Assert.ThrowsAsync<GoogleHealthException>(async () =>
        {
            if (stage == "authorization_code") await client.ExchangeAuthorizationCodeAsync([], default);
            else if (stage == "token_refresh") await client.RefreshAccessTokenAsync([], default);
            else await client.AccountKeyAsync("access-token", default);
        });

        Assert.Equal("invalid_token_response", exception.Message);
        Assert.Equal(stage, exception.Stage);
        Assert.Null(exception.InnerException);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "google_unavailable")]
    public async Task A_token_refusal_that_names_no_error_can_be_tried_again(HttpStatusCode status, string expected)
    {
        foreach (var body in new[] { "", "<html>", "[]", "{}", """{"error":{"message":"busy"}}""" })
        {
            var error = await Assert.ThrowsAsync<GoogleHealthException>(
                () => CreateClient(body, status).RefreshAccessTokenAsync([], default));

            Assert.Equal((expected, false), (error.Message, error.RequiresReconnect));
        }
    }

    [Fact]
    public async Task An_account_is_known_by_a_key_that_is_the_same_each_time_and_does_not_show_its_google_id()
    {
        var first = await CreateClient("""{"sub":"subject-1"}""", HttpStatusCode.OK).AccountKeyAsync("access", default);
        var again = await CreateClient("""{"sub":"subject-1","extra":1}""", HttpStatusCode.OK).AccountKeyAsync("other", default);
        var other = await CreateClient("""{"sub":"subject-2"}""", HttpStatusCode.OK).AccountKeyAsync("access", default);

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.DoesNotContain("subject", first, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"sub\":null}")]
    [InlineData("{\"sub\":42}")]
    [InlineData("{\"sub\":\" \"}")]
    public async Task An_account_Google_does_not_name_is_refused(string body)
    {
        var error = await Assert.ThrowsAsync<GoogleHealthException>(
            () => CreateClient(body, HttpStatusCode.OK).AccountKeyAsync("access", default));

        Assert.Equal(("invalid_token_response", "account_identity"), (error.Message, error.Stage));
    }

    private static GoogleHealthOAuthClient CreateClient(string responseBody, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        new(new HttpClient(new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        })), timeProvider: TimeProvider.System);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }
}
