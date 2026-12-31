using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Controllers.V4.Connectors;

/// <summary>
/// Outbound webhook notifications. Send a test payload to a webhook. The read and update operations
/// are not implemented and return <c>501</c>.
/// </summary>
/// <remarks>
/// The <c>POST /test</c> endpoint sends a test payload via <see cref="WebhookRequestSender"/>.
/// The GET/PUT pair has no storage behind it — see <see cref="NoStorageDetail"/>.
/// </remarks>
/// <seealso cref="WebhookRequestSender"/>
/// <seealso cref="WebhookNotificationSettings"/>
[ApiController]
[Tags("Connectors")]
[Route("api/v4/ui-settings/notifications/webhooks")]
[Authorize]
// Choosing where a tenant's alerts are delivered, and dispatching from the server to a
// caller-named host, are tenant administration. The GET is left on [Authorize] alone: it exposes
// no tenant state.
public class WebhookSettingsController(
    WebhookRequestSender requestSender)
    : ControllerBase
{
    /// <summary>
    /// Why the GET/PUT pair reports 501 instead of persisting. The alert engine addresses
    /// webhooks per rule — an <c>alert_rule_channels</c> row with
    /// <see cref="Core.Models.Alerts.ChannelType.Webhook"/> whose destination holds the URLs and
    /// whose secret signs them — so there is no tenant-wide record to read or write. A 200 here
    /// reported a save that never happened, on the alerting path.
    /// </summary>
    private const string NoStorageDetail =
        "Tenant-wide webhook settings are not stored. Webhook destinations belong to individual "
        + "alert rules: attach a webhook channel to a rule via /api/v4/alert-rules instead.";

    /// <summary>Gets the webhook notification settings for the current tenant.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(WebhookNotificationSettings), 200)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status501NotImplemented)]
    public ActionResult<WebhookNotificationSettings> GetWebhookSettings() => NotStored();

    /// <summary>Saves webhook notification settings.</summary>
    [HttpPut]
    [RequireScope(Scope.TenantSettings)]
    [ProducesResponseType(typeof(WebhookNotificationSettings), 200)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status501NotImplemented)]
    public ActionResult<WebhookNotificationSettings> SaveWebhookSettings(
        [FromBody] WebhookNotificationSettings settings
    ) => NotStored();

    private ObjectResult NotStored() => Problem(
        detail: NoStorageDetail,
        statusCode: StatusCodes.Status501NotImplemented,
        title: "Not Implemented"
    );

    /// <summary>
    /// Tests webhook settings by posting a test payload to each supplied URL. Private destinations
    /// require <c>WebhookDelivery:AllowPrivateDestinations</c> to be enabled. Refused destinations
    /// appear in <c>failedUrls</c>.
    /// </summary>
    /// <remarks>
    /// The demo's shared visitor cannot use this endpoint because the server posts to caller-chosen
    /// URLs from inside the deployment network. When the operator enables
    /// <c>WebhookDelivery:AllowPrivateDestinations</c>, those URLs can include private destinations.
    /// </remarks>
    [HttpPost("test")]
    [DenyDemoSubject]
    [RequireScope(Scope.TenantSettings)]
    [ProducesResponseType(typeof(WebhookTestResult), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult<WebhookTestResult>> TestWebhookSettings(
        [FromBody] WebhookTestRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var urls = request.Urls;

        if (urls == null || urls.Count == 0)
        {
            return this.BadRequestProblem("Webhook URLs are required");
        }

        var secret = request.Secret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            return this.BadRequestProblem("Webhook secret is required");
        }

        // The test payload attributes the dispatch to the caller. A subject-less caller (the
        // instance key, a guest session) is reported as null rather than as a stand-in
        // identity the receiving endpoint could mistake for a real subject.
        var userId = HttpContext.GetSubjectIdString();
        var payload = JsonSerializer.Serialize(
            new
            {
                kind = "webhook_test",
                userId
            }
        );

        var failedUrls = await requestSender.SendAsync(
            urls,
            payload,
            secret,
            "a webhook test",
            cancellationToken
        );

        return Ok(
            new WebhookTestResult
            {
                Ok = failedUrls.Count == 0,
                FailedUrls = failedUrls.ToArray(),
            }
        );
    }
}

public sealed class WebhookTestRequest
{
    [MaxLength(WebhookRequestSender.MaxUrls)]
    public List<string> Urls { get; set; } = [];
    public string? Secret { get; set; }
}

public sealed class WebhookTestResult
{
    public bool Ok { get; init; }
    public string[] FailedUrls { get; init; } = [];
}
