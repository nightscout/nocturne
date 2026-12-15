using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Services;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// How each data source id is named. Carries no authorization attribute, so the fallback
/// <c>HasPermissions</c> policy applies and a public share can name the sources in its chart dialogs.
/// </summary>
[ApiController]
[Tags("Platform")]
[Route("api/v4/data-source-labels")]
[Produces("application/json")]
public class DataSourceLabelsController : ControllerBase
{
    /// <summary>
    /// Get how each data source id is named: a brand name when the source has one, else a kind.
    /// Includes the ids connectors wrote before they were renamed. This is the registry, not what
    /// the tenant has received, so it holds no tenant data.
    /// </summary>
    /// <returns>One entry per known data source id</returns>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<DataSourceLabel>), 200)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public ActionResult<List<DataSourceLabel>> GetDataSourceLabels() =>
        Ok(ConnectorMetadataService.GetDataSourceLabels().ToList());
}
