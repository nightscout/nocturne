using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>Where on the body a set, a pod, a sensor or an injection went in, sent with the record of it.</summary>
public class SiteRequest
{
    /// <summary>The zone it went in.</summary>
    public BodySite? Zone { get; set; }

    /// <summary>An arrow: a place within the zone, or the way a pod points. Not for an injection.</summary>
    public SiteArrow? Arrow { get; set; }

    internal InlineSite ForCreate() => new(Zone!.Value, Arrow, OnlyIfNone: true);

    internal InlineSite ForUpdate() => new(Zone!.Value, Arrow);
}
