using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Connectors;

/// <summary>
/// Connects a Glooko XT account. Request a code with the email and password of the account. Glooko XT sends
/// the code to that email. Then complete the connection with the code.
/// </summary>
/// <remarks>
/// Only the emailed code yields the token that the connector runs on, so no background job can sign in. The
/// password is used for the one request and never stored.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("Glooko XT Connect")]
[Tags("Connectors")]
[Route("api/v4/connectors/glookoxt/connect")]
[Authorize]
[RequireScope(Scope.TenantSettings)]
// Every demo visitor is the same member, so a visitor who signed in with a real account would share its data and
// email with all later ones. Refused here, before the code is used up.
[DenyDemoSubject]
[ErrorEnvelope]
public class GlookoXtConnectController(
    IConnectorConfigurationService configService,
    IServiceProvider services,
    ILogger<GlookoXtConnectController> logger) : ControllerBase
{
    private static readonly string ConnectorName =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoXtConnectorConfiguration)).ConnectorId;

    private const string Actor = "glookoxt-connect";

    /// <summary>
    /// Checks the email and password with Glooko XT, which then sends a code to the email of the account.
    /// </summary>
    [HttpPost("request-code")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> RequestCode([FromBody] GlookoXtRequestCodeRequest request, CancellationToken ct)
    {
        var email = request.Email.Trim();
        if (email.Length == 0 || request.Password.Length == 0)
            return this.BadRequestProblem("Email and password are required.");
        if (LoginClient() is not { } login)
            return TurnedOff();

        return Refusal(await login.RequestCodeAsync(email, request.Password, ct), "that email and password")
               ?? NoContent();
    }

    /// <summary>
    /// Exchanges the code for an access token, and stores the token and the email of the account.
    /// </summary>
    [HttpPost("complete")]
    [RemoteCommand(Invalidates = ["Configuration_GetConfiguration", "Configuration_GetAllConnectorStatus"])]
    [ProducesResponseType(typeof(GlookoXtConnectCompleteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<GlookoXtConnectCompleteResponse>> Complete(
        [FromBody] GlookoXtCompleteRequest request, CancellationToken ct)
    {
        var email = request.Email.Trim();
        var code = request.Code.Trim();
        if (email.Length == 0 || code.Length == 0)
            return this.BadRequestProblem("Email and code are required.");
        if (LoginClient() is not { } login)
            return TurnedOff();

        var answer = await login.RedeemCodeAsync(email, code, ct);
        if (Refusal(answer, "that code") is { } refusal)
            return refusal;

        await configService.SaveSecretsAsync(
            ConnectorName, new Dictionary<string, string> { ["accessToken"] = answer.Token! },
            User.Identity?.Name ?? Actor, saver: null, ct);
        await PersistEmailAsync(email, ct);
        logger.LogInformation("Glooko XT connect completed");

        return Ok(new GlookoXtConnectCompleteResponse
        {
            Email = email,
            TokenExpiresAt = GlookoXtJwt.TryGetExpiry(answer.Token),
        });
    }

    /// <summary>Null when the instance has the connector switched off, which leaves its services unregistered.</summary>
    private GlookoXtLoginClient? LoginClient() => services.GetService<GlookoXtLoginClient>();

    private ObjectResult TurnedOff() => Problem(
        detail: "The Glooko XT connector is turned off on this server.", statusCode: StatusCodes.Status503ServiceUnavailable);

    private ActionResult? Refusal(GlookoXtLoginAnswer answer, string what) => answer.Outcome switch
    {
        GlookoXtLoginOutcome.Accepted => null,
        GlookoXtLoginOutcome.Refused => this.BadRequestProblem($"Glooko XT did not accept {what}."),
        _ => Problem(
            detail: "Glooko XT did not answer. Try again later.", statusCode: StatusCodes.Status503ServiceUnavailable),
    };

    /// <summary>
    /// Writes the email into the stored settings, which a save replaces as a whole. A failure leaves the token
    /// stored, and the person can still enter the email in the form.
    /// </summary>
    private async Task PersistEmailAsync(string email, CancellationToken ct)
    {
        try
        {
            var existing = (await configService.GetConfigurationAsync(ConnectorName, ct))?.Configuration;
            var settings = existing is null ? [] : JsonNode.Parse(existing.RootElement.GetRawText())!.AsObject();
            settings["email"] = email;
            using var merged = JsonDocument.Parse(settings.ToJsonString());
            await configService.SaveConfigurationAsync(ConnectorName, merged, User.Identity?.Name ?? Actor, ct: ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Glooko XT connect: could not store the email of the account");
        }
    }
}

public class GlookoXtRequestCodeRequest
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class GlookoXtCompleteRequest
{
    public string Email { get; set; } = string.Empty;

    /// <summary>The code that Glooko XT sent to the email.</summary>
    public string Code { get; set; } = string.Empty;
}

public class GlookoXtConnectCompleteResponse
{
    public string Email { get; set; } = string.Empty;

    /// <summary>When the sign-in ends and must be done again, or null when the token does not say.</summary>
    public DateTime? TokenExpiresAt { get; set; }
}
