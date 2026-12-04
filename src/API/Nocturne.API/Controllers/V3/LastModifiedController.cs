using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using System.Linq;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout lastModified: the time each collection was last modified, so a client can decide which
/// collections to sync.
/// </summary>
/// <remarks>
/// Used by clients (particularly AAPS). A storage failure answers 500, not an empty map, so a sync client
/// reports and retries instead of reading "nothing changed".
/// </remarks>
/// <seealso cref="IStatusService"/>
/// <seealso cref="LastModifiedResponse"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
public class LastModifiedController : ControllerBase
{
    private readonly IStatusService _statusService;
    private readonly ILogger<LastModifiedController> _logger;

    public LastModifiedController(
        IStatusService statusService,
        ILogger<LastModifiedController> logger
    )
    {
        _statusService = statusService;
        _logger = logger;
    }

    /// <summary>
    /// Get last modified timestamps for the collections the caller can read.
    /// </summary>
    /// <returns>A <see cref="LastModifiedResponse"/> with per-collection timestamps and server time.</returns>
    /// <response code="200">Last modified timestamps for each collection the caller can read.</response>
    /// <response code="401">No credential, or one that was rejected.</response>
    /// <response code="500">The timestamps could not be read.</response>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/lastModified")]
    [ErrorEnvelope(Message = ApplicationConstants.NightscoutApi.StorageError)]
    [ProducesResponseType(typeof(V3Envelope<V3LastModifiedResult>), 200)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<V3Envelope<V3LastModifiedResult>>> GetLastModified()
    {
        var lastModified = await _statusService.GetLastModifiedAsync();

        _logger.LogDebug("Successfully generated last modified response");

        return Ok(ToV3Envelope(lastModified));
    }

    /// <summary>
    /// Convert a <see cref="LastModifiedResponse"/> to the Nightscout V3 envelope AAPS expects:
    /// <c>{ status, result: { srvDate, collections } }</c> with Unix-millisecond timestamps and
    /// lowercase collection keys (singular <c>profile</c>, lowercase <c>devicestatus</c>).
    /// </summary>
    private static V3Envelope<V3LastModifiedResult> ToV3Envelope(LastModifiedResponse lastModified)
    {
        var collections = new Dictionary<string, long>();

        void Add(string key, DateTime? value)
        {
            if (value.HasValue)
                collections[key] = value.Value.ToMills();
        }

        Add("entries", lastModified.Entries);
        Add("treatments", lastModified.Treatments);
        Add("profile", lastModified.Profile);
        Add("devicestatus", lastModified.DeviceStatus);
        Add("food", lastModified.Food);
        Add("settings", lastModified.Settings);
        Add("activity", lastModified.Activity);

        foreach (var kvp in lastModified.Additional.Where(kvp => kvp.Key != "auth"))
        {
            // Exclude internal keys (e.g. auth) that are not sync collections.
            Add(kvp.Key, kvp.Value);
        }

        return new V3Envelope<V3LastModifiedResult>
        {
            Result = new V3LastModifiedResult
            {
                SrvDate = lastModified.ServerTime.ToMills(),
                Collections = collections,
            },
        };
    }
}
