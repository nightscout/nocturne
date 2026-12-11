using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Tells the operator that a member confirmed their own email address, by the contract of
/// <see cref="OperatorConfiguration.EmailConfirmedWebhookUrl"/>.
/// </summary>
public interface IEmailConfirmedNotifier
{
    /// <summary>
    /// Starts telling the operator and returns without waiting on the operator: a slow or failing
    /// receiver must not hold up what confirmed the address. Call it once the confirmation is stored.
    /// The returned task completes when delivery ends and never faults; only a test awaits it.
    /// </summary>
    Task NotifyAsync(Guid subjectId);
}

/// <summary>The message <see cref="OperatorConfiguration.EmailConfirmedWebhookUrl"/> receives.</summary>
public sealed record EmailConfirmedMessage(Guid SubjectId, string Email, DateTime ConfirmedAt);

/// <summary>
/// Posts each confirmation to <see cref="OperatorConfiguration.EmailConfirmedWebhookUrl"/>, in the
/// shape that property documents. Unset, it sends nothing. Its repositories are resolved from the
/// root, so delivery reads nothing of the request that started it.
/// </summary>
public sealed class OperatorWebhookEmailConfirmedNotifier(
    IHttpClientFactory httpClientFactory,
    IOptions<OperatorConfiguration> config,
    ISubjectRepository subjects,
    ITenantMembershipRepository members,
    TimeProvider time,
    ILogger<OperatorWebhookEmailConfirmedNotifier> logger) : IEmailConfirmedNotifier
{
    /// <summary>The wait before each attempt after the first.</summary>
    public static readonly TimeSpan[] Retries = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <inheritdoc />
    public Task NotifyAsync(Guid subjectId)
    {
        var url = config.Value.EmailConfirmedWebhookUrl;
        if (string.IsNullOrWhiteSpace(url))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            try
            {
                if (await MessageForAsync(subjectId) is { } message)
                    await DeliverAsync(url, message);
            }
            catch (Exception ex)
            {
                // The type only: an exception message can carry the URL, and its secret, or the body.
                logger.LogError(
                    "The email-confirmed webhook call for subject {SubjectId} failed: {Error}", subjectId, ex.GetType().Name);
            }
        });
    }

    /// <summary>
    /// The message for the address as stored now; null when it is no longer confirmed or the subject
    /// owns no site.
    /// </summary>
    private async Task<EmailConfirmedMessage?> MessageForAsync(Guid subjectId)
    {
        if (await subjects.GetAsync(subjectId, CancellationToken.None) is not { Email: { } email, EmailConfirmedAt: { } confirmedAt })
            return null;

        var memberships = await members.ListMembershipsOfSubjectAsync(
            subjectId, time.GetUtcNow().UtcDateTime, CancellationToken.None);
        return memberships.Any(m => m.Membership.IsOwner)
            ? new EmailConfirmedMessage(subjectId, email, DateTime.SpecifyKind(confirmedAt, DateTimeKind.Utc))
            : null;
    }

    private async Task DeliverAsync(string url, EmailConfirmedMessage message)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await OperatorWebhook.PostAsync(
                httpClientFactory.CreateClient(OperatorWebhook.EmailConfirmedClient), url, message, CancellationToken.None);
            if (result.Outcome == OperatorWebhookOutcome.Answered)
                return;

            if (attempt == Retries.Length || !MayPassOnRetry(result))
            {
                // Never the address: the log names the subject and how the last call ended.
                logger.LogWarning(
                    "The email-confirmed webhook did not take the confirmation for subject {SubjectId} after {Attempts} attempts: {Outcome} {StatusCode} {Detail}",
                    message.SubjectId, attempt + 1, result.Outcome, result.StatusCode, result.Detail);
                return;
            }

            await Task.Delay(Retries[attempt], time);
        }
    }

    private static bool MayPassOnRetry(OperatorWebhookResult result) => result.Outcome switch
    {
        OperatorWebhookOutcome.Unreachable or OperatorWebhookOutcome.TimedOut => true,
        OperatorWebhookOutcome.Refused => result.StatusCode is >= 500 or 408 or 429,
        _ => false,
    };
}
