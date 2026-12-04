using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// Platform administrator rights of a user account. Grant or remove the right for one account. The
/// last platform administrator cannot be removed.
/// </summary>
/// <remarks>
/// Grants and removes the platform admin role of a subject.
/// Restricted to users with the <c>platform_admin</c> role. Allowed during initial setup so that
/// an administrator can manage accounts before normal login is possible.
/// </remarks>
[ApiController]
[Tags("TenantAdmin")]
[Route("api/v4/admin/subjects")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
[AllowDuringSetup]
public class SubjectAdminController : ControllerBase
{
    private readonly ISubjectRepository _subjects;

    public SubjectAdminController(ISubjectRepository subjects) => _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));

    /// <summary>
    /// Grant or revoke platform admin for a subject.
    /// Blocks self-demotion if the caller is the last platform admin.
    /// </summary>
    [HttpPut("{id:guid}/platform-admin")]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetPlatformAdmin(Guid id, [FromBody] SetPlatformAdminRequest request)
    {
        var subject = await _subjects.GetAsync(id, HttpContext.RequestAborted);
        if (subject is null || !AccountOfThisServer.Is(subject.Kind)) return NotFound();

        if (!request.IsPlatformAdmin)
        {
            // Block demotion if this is the last platform admin
            var adminCount = await _subjects.CountPlatformAdminsAsync(HttpContext.RequestAborted);
            if (adminCount <= 1 && subject.IsPlatformAdmin)
            {
                return this.ProblemWithCode(
                    "last_platform_admin",
                    "Cannot demote the last platform admin. Promote another user first.",
                    StatusCodes.Status409Conflict,
                    "Conflict");
            }
        }

        await _subjects.UpdateAsync(id, new SubjectEdit(IsPlatformAdmin: request.IsPlatformAdmin), HttpContext.RequestAborted);

        return NoContent();
    }
}

public record SetPlatformAdminRequest(bool IsPlatformAdmin);
