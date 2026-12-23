using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4;

/// <summary>
/// Known insulin formulations. Read the full catalog, or the formulations in one category.
/// </summary>
/// <remarks>
/// The insulin catalog is a read-only in-memory registry of known insulin formulations
/// stored in <see cref="InsulinCatalog"/>. Entries can be filtered by <see cref="InsulinCategory"/>
/// (e.g., <c>RapidActing</c>, <c>LongActing</c>, <c>Intermediate</c>).
/// </remarks>
/// <seealso cref="InsulinCatalog"/>
/// <seealso cref="InsulinFormulation"/>
/// <seealso cref="InsulinCategory"/>
[ApiController]
[Route("api/v4/insulins")]
[Tags("Metadata")]
[Authorize]
public class InsulinCatalogController : ControllerBase
{
    /// <summary>
    /// Get the insulin formulations a person can pick.
    /// </summary>
    [HttpGet("catalog")]
    [RemoteQuery]
    public ActionResult<IReadOnlyList<InsulinFormulation>> GetCatalog()
    {
        return Ok(InsulinCatalog.GetAll());
    }

    /// <summary>
    /// Get the catalogue formulation a typed insulin name holds, if any.
    /// </summary>
    /// <param name="name">The name a person typed, such as "Humalog" or "NovoLog KwikPen".</param>
    [HttpGet("catalog/match")]
    [RemoteQuery]
    public ActionResult<InsulinNameMatch> GetNameMatch([FromQuery] string? name)
    {
        return Ok(new InsulinNameMatch { Formulation = InsulinCatalog.MatchName(name) });
    }

    /// <summary>
    /// Get insulin formulations filtered by category.
    /// </summary>
    [HttpGet("catalog/{category}")]
    public ActionResult<IReadOnlyList<InsulinFormulation>> GetCatalogByCategory(InsulinCategory category)
    {
        return Ok(InsulinCatalog.GetByCategory(category));
    }
}
