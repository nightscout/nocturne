using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services;
using Nocturne.Core.Contracts.Content;
using Nocturne.Core.Models.Content;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// Community content contributions. Submit a contribution.
/// </summary>
[ApiController]
[Tags("Platform")]
[Authorize]
[Route("api/v4/content")]
public class ContentContributionsController(
    IContentContributionService contentService,
    ILogger<ContentContributionsController> logger) : ControllerBase
{
    internal const int MaxContentBytes = 512 * 1024;
    internal const int MaxTitleLength = 200;

    /// <summary>A page of <see cref="MaxContentBytes"/> whose every character JSON escapes, and the other fields.</summary>
    private const int MaxBodyBytes = 6 * MaxContentBytes + 64 * 1024;

    [HttpPost("contributions")]
    [DenyDemoSubject]
    [EnableRateLimiting(ServiceRegistrationExtensions.ContributionsRateLimitPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(ContentContributionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<ContentContributionResponse>> SubmitContribution(
        [FromBody] ContentContributionRequest request, CancellationToken ct)
    {
        var validationError = Validate(request);
        if (validationError is not null)
            return validationError;

        Func<Task<ContentContributionResponse>> submit = contentService.HasLocalPat
            ? () => contentService.SubmitAsync(request, ct)
            : () => contentService.RelayAsync(request, ct);

        return await SubmitAsync(submit, "content contribution", ct);
    }

    /// <summary>
    /// Anonymous ingress for contributions relayed from instances or tools
    /// without their own PAT (the nocturne.run side of the relay).
    /// </summary>
    [HttpPost("relay")]
    [AllowAnonymous]
    [EnableRateLimiting(ServiceRegistrationExtensions.ContributionsRateLimitPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<ActionResult<ContentContributionResponse>> AcceptRelayedContribution(
        [FromBody] ContentContributionRequest request, CancellationToken ct)
    {
        if (!contentService.AcceptsRelay)
            return NotFound();

        var validationError = Validate(request);
        if (validationError is not null)
            return validationError;

        return await SubmitAsync(
            () => contentService.SubmitAsync(request, ct), "relayed content contribution", ct);
    }

    /// <summary>
    /// One error policy for both ingresses, so the direct and relayed paths
    /// cannot answer the same failure differently.
    /// </summary>
    private async Task<ActionResult<ContentContributionResponse>> SubmitAsync(
        Func<Task<ContentContributionResponse>> submit, string logContext, CancellationToken ct)
    {
        try
        {
            return StatusCode(201, await submit());
        }
        // Same policy as the translation ingresses: a caller that went away is not
        // an upstream failure, and the guard reads the token rather than the type
        // because an HttpClient timeout also surfaces as OperationCanceledException.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException
            or OperationCanceledException
            or JsonException
            or InvalidOperationException)
        {
            logger.LogError(ex, "Failed to submit {LogContext}", logContext);
            return Problem(detail: "Failed to submit the contribution. Try again later.",
                statusCode: 502, title: "Bad Gateway");
        }
    }

    internal ObjectResult? Validate(ContentContributionRequest request)
    {
        // Bound the path independently of the allowlist: the value is echoed
        // into a branch name, a commit message and a PR body.
        if (request.Path.Length > ContributionValidation.MaxPathLength
            || !GitHubContentService.AllowedPathPattern().IsMatch(request.Path))
            return this.BadRequestProblem("Path must be a portal blog or docs .svx file");

        if (string.IsNullOrWhiteSpace(request.Content)
            || System.Text.Encoding.UTF8.GetByteCount(request.Content) > MaxContentBytes)
            return this.BadRequestProblem("Content is required and must be under 512 KB");

        if (ContributedPageRules.Check(request.Content) is { } refusal)
            return this.BadRequestProblem(refusal);

        if (string.IsNullOrWhiteSpace(request.Title)
            || request.Title.Length > MaxTitleLength
            || request.Title.Any(char.IsControl))
            return this.BadRequestProblem($"Title is required, must be under {MaxTitleLength} characters, and cannot contain control characters");

        return ContributionValidation.ValidateContributor(request.Contributor, request.Note) is { } reason
            ? this.BadRequestProblem(reason)
            : null;
    }
}
