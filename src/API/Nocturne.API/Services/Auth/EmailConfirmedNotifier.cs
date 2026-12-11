using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Tells the operator that a member confirmed their own email address. Only a confirmation the
/// member made is told: following the confirmation link, a provider sign-in that verified the
/// address, or linking a provider whose verified address is the one on the account. One the
/// operator made through the admin API is not, so the operator never hears back its own write.
/// </summary>
public interface IEmailConfirmedNotifier
{
    /// <summary>
    /// Starts telling the operator and returns without waiting on the operator: a slow or failing
    /// receiver must not hold up the sign-in or link that confirmed the address. The returned task
    /// completes when the call does and never faults; only a test awaits it.
    /// </summary>
    Task NotifyAsync(Guid subjectId, string email, DateTime confirmedAt);
}

/// <summary>The message <see cref="OperatorConfiguration.EmailConfirmedWebhookUrl"/> receives.</summary>
public sealed record EmailConfirmedMessage(Guid SubjectId, string Email, DateTime ConfirmedAt);

/// <summary>
/// Posts each confirmation to <see cref="OperatorConfiguration.EmailConfirmedWebhookUrl"/>, in the
/// shape that property documents. Unset, it sends nothing.
/// </summary>
public sealed class OperatorWebhookEmailConfirmedNotifier(
    IHttpClientFactory httpClientFactory,
    IOptions<OperatorConfiguration> config,
    ILogger<OperatorWebhookEmailConfirmedNotifier> logger) : IEmailConfirmedNotifier
{
    /// <inheritdoc />
    public Task NotifyAsync(Guid subjectId, string email, DateTime confirmedAt)
    {
        var url = config.Value.EmailConfirmedWebhookUrl;
        if (string.IsNullOrWhiteSpace(url))
            return Task.CompletedTask;

        var message = new EmailConfirmedMessage(subjectId, email.Trim(), DateTime.SpecifyKind(confirmedAt, DateTimeKind.Utc));
        return Task.Run(async () =>
        {
            try
            {
                var result = await OperatorWebhook.PostAsync(
                    httpClientFactory.CreateClient(OperatorWebhook.EmailConfirmedClient), url, message, CancellationToken.None);
                if (result.Outcome != OperatorWebhookOutcome.Answered)
                    // Never the address: the log names the subject and how the call ended.
                    logger.LogWarning(
                        "The email-confirmed webhook did not take the confirmation for subject {SubjectId}: {Outcome} {StatusCode} {Detail}",
                        subjectId, result.Outcome, result.StatusCode, result.Detail);
            }
            catch (Exception ex)
            {
                // The type only: an exception message can carry the URL, and its secret, or the body.
                logger.LogError(
                    "The email-confirmed webhook call for subject {SubjectId} failed: {Error}", subjectId, ex.GetType().Name);
            }
        });
    }
}
