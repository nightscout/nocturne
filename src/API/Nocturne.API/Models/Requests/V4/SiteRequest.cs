using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>Where on the body a set, a pod, a sensor or an injection went in, sent with the record of it.</summary>
public class SiteRequest
{
    /// <summary>The zone it went in.</summary>
    public BodySite? Zone { get; set; }

    /// <summary>Which way it points. Not for an injection.</summary>
    public Orientation? Orientation { get; set; }

    internal InlineSite ForCreate() => new(Zone!.Value, Orientation, OnlyIfNone: true);

    internal InlineSite ForUpdate() => new(Zone!.Value, Orientation);
}
