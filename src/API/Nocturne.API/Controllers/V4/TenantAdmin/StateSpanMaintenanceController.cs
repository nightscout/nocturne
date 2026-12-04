using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// Admin maintenance over stored state spans. Sits beside deduplication: both reconcile what
/// several imports left behind, here a device's mode reported as many short same-state spans.
/// </summary>
[ApiController]
[Tags("TenantAdmin")]
[Route("api/v4/admin/state-spans")]
[Produces("application/json")]
[RequireSuperuser]
public class StateSpanMaintenanceController(IStateSpanService stateSpanService) : ControllerBase
{
    /// <inheritdoc cref="IStateSpanService.FoldStoredSpansAsync"/>
    [HttpPost("fold")]
    [RemoteCommand]
    [ProducesResponseType(typeof(StateSpanFoldResult), 200)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<StateSpanFoldResult>> FoldStoredSpans(CancellationToken cancellationToken = default) =>
        Ok(await stateSpanService.FoldStoredSpansAsync(cancellationToken));
}
