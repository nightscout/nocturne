using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Shared.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

/// <summary>
/// Covers what a signature-verifying receiver sees for a real alert: a channel carrying a signing
/// secret must produce the same signed request the webhook test button produces, and a channel
/// without one must stay unsigned so receivers that never verified keep working.
/// </summary>
[Trait("Category", "Unit")]
public class WebhookProviderTests
{
    private const string PlaintextSecret = "not-a-real-secret";

    [Fact]
    public async Task SendAsync_signs_the_request_with_the_channels_secret()
    {
        var (provider, handler, encryption) = CreateProvider();

        await provider.SendAsync(
            WebhookTestHarness.Url, encryption.Encrypt(PlaintextSecret), Payload(), null, CancellationToken.None);

        handler.Signature.Should()
            .Be(WebhookSignature.Create(PlaintextSecret, handler.CapturedBody!, handler.Timestamp));
        handler.CapturedHeaders["X-Nocturne-Signature-Version"].Should().Be("v1");
    }

    /// <summary>A receiver computes the signature on its own, so a change of its form refuses every alert there.</summary>
    [Fact]
    public void The_signature_is_the_hex_HMAC_SHA256_of_the_timestamp_a_dot_and_the_body()
    {
        WebhookSignature.Create(PlaintextSecret, """{"glucoseValue":52}""", 1766534400)
            .Should().Be("2496ebcde7fc231b70daff191e9430ceb3510fc6244aff2593bf3d231c1140ce");
    }

    [Fact]
    public async Task SendAsync_stamps_the_request_with_the_time_in_seconds()
    {
        var handler = new WebhookTestHarness.CapturingWebhookHandler();
        var encryption = WebhookTestHarness.Encryption();
        var at = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        var provider = new WebhookProvider(
            WebhookTestHarness.Sender(handler, timeProvider: new FakeTimeProvider(at)), encryption,
            NullLogger<WebhookProvider>.Instance);

        await provider.SendAsync(
            WebhookTestHarness.Url, encryption.Encrypt(PlaintextSecret), Payload(), null, CancellationToken.None);

        handler.Timestamp.Should().Be(at.ToUnixTimeSeconds());
    }

    /// <summary>The row stands for every address of the channel, so it is delivered only when all of them have it.</summary>
    [Fact]
    public async Task SendAsync_fails_when_one_of_several_addresses_fails()
    {
        var (provider, handler, _) = CreateProvider();

        var send = () => provider.SendAsync(
            $"{WebhookTestHarness.Url},https://169.254.169.254/hook", null, Payload(), null, CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*1 of 2*");
        handler.CapturedBody.Should().NotBeNull("the other address still gets the alert");
    }

    [Fact]
    public async Task SendAsync_without_a_secret_sends_unsigned()
    {
        var (provider, handler, _) = CreateProvider();

        await provider.SendAsync(WebhookTestHarness.Url, null, Payload(), null, CancellationToken.None);

        handler.CapturedBody.Should().NotBeNull();
        handler.Signature.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_fails_the_delivery_when_the_stored_secret_cannot_be_decrypted()
    {
        var (provider, handler, _) = CreateProvider();

        var send = () => provider.SendAsync(
            WebhookTestHarness.Url, "not-valid-ciphertext", Payload(), null, CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*could not be decrypted*");
        handler.CapturedBody.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_fails_the_delivery_with_the_not_configured_error_when_no_instance_key_is_set()
    {
        var handler = new WebhookTestHarness.CapturingWebhookHandler();
        var provider = new WebhookProvider(
            WebhookTestHarness.Sender(handler),
            new SecretEncryptionService(new ConfigurationBuilder().Build(), NullLogger<SecretEncryptionService>.Instance),
            NullLogger<WebhookProvider>.Instance);

        var send = () => provider.SendAsync(
            WebhookTestHarness.Url, "stored-ciphertext", Payload(), null, CancellationToken.None);

        await send.Should().ThrowAsync<SecretEncryptionNotConfiguredException>()
            .WithMessage("Secret encryption is not configured. Ensure instance key is set.");
        handler.CapturedBody.Should().BeNull();
    }

    /// <summary>An alert that nobody received is a failed delivery, not a delivered one.</summary>
    [Theory]
    [InlineData(WebhookTestHarness.Url, true)]
    [InlineData("https://169.254.169.254/hook", false)]
    public async Task SendAsync_that_the_receiver_refuses_or_the_address_policy_stops_fails(string url, bool reached)
    {
        var handler = new WebhookTestHarness.CapturingWebhookHandler(System.Net.HttpStatusCode.InternalServerError);
        var provider = new WebhookProvider(
            WebhookTestHarness.Sender(handler), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance);

        var send = () => provider.SendAsync(url, null, Payload(), null, CancellationToken.None);

        await send.Should().ThrowAsync<Exception>();
        (handler.CapturedBody is not null).Should().Be(reached);
    }

    private static (WebhookProvider Provider, WebhookTestHarness.CapturingWebhookHandler Handler,
        ISecretEncryptionService Encryption) CreateProvider()
    {
        var handler = new WebhookTestHarness.CapturingWebhookHandler();
        var encryption = WebhookTestHarness.Encryption();

        var provider = new WebhookProvider(
            WebhookTestHarness.Sender(handler),
            encryption,
            NullLogger<WebhookProvider>.Instance);

        return (provider, handler, encryption);
    }

    private static AlertPayload Payload() => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Low",
        Severity = AlertRuleSeverity.Warning,
        TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        GlucoseValue = 62,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Subject",
        ExcursionId = Guid.Empty,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 1,
    };
}
