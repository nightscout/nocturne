using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where on the body an infusion set, a sensor or an injection went, from its
/// <see cref="IV4Record.Timestamp"/> (when it was placed) to <see cref="RemovedAt"/>.
/// </summary>
/// <remarks>
/// A record of its own rather than fields of the event that placed it: a connector re-sync rewrites
/// its rows, and a site the user set would go with them. It links to at most one source
/// (<see cref="DeviceEventId"/>, <see cref="BolusId"/> or <see cref="BasalInjectionId"/>), and a
/// source has at most one live placement.
/// </remarks>
[JsonSchemaFlatten]
public class SitePlacement : V4RecordBase
{
    public SitePlacementKind Kind { get; set; }

    /// <summary>Null while the placement is still worn. An injection is removed when it is placed.</summary>
    public DateTime? RemovedAt { get; set; }

    public BodySite BodySite { get; set; }

    /// <summary>The string a <see cref="BodySite.Other"/> was given, sent back as it came.</summary>
    public string? RawBodySite { get; set; }

    public Orientation? Orientation { get; set; }

    /// <summary>An arrow no <see cref="V4.Orientation"/> names, sent back as it came.</summary>
    public string? RawOrientation { get; set; }

    public Guid? DeviceEventId { get; set; }

    public Guid? BolusId { get; set; }

    public Guid? BasalInjectionId { get; set; }

    public Guid? TrackerInstanceId { get; set; }

    public Guid? PatientDeviceId { get; set; }

    public bool PlacedAtSetByUser { get; set; }

    public bool RemovedAtSetByUser { get; set; }

    /// <summary>Whether a person set the site or edited it, which keeps it over the one of a duplicate of its event.</summary>
    public bool EditedByUser { get; set; }

    /// <summary>What a person wrote about the site. It stays in Nocturne: no other app is sent it.</summary>
    public string? Notes { get; set; }

    /// <summary>The change or end event that closed the placement, when one did.</summary>
    public Guid? ClosedByDeviceEventId { get; set; }

    /// <summary>The placement of a stored <paramref name="injection"/> at <paramref name="site"/>.</summary>
    public static SitePlacement OfInjection(BasalInjection injection, InlineSite site) => new()
    {
        Kind = SitePlacementKind.Injection,
        Timestamp = injection.Timestamp,
        RemovedAt = injection.Timestamp,
        BodySite = site.Zone,
        BasalInjectionId = injection.Id,
        PatientDeviceId = injection.PatientDeviceId,
        DataSource = injection.DataSource,
        CorrelationId = injection.CorrelationId,
        UtcOffset = injection.UtcOffset,
        EditedByUser = true,
    };
}

[JsonConverter(typeof(JsonStringEnumConverter<SitePlacementKind>))]
public enum SitePlacementKind
{
    /// <summary>An infusion set, a pod or a patch pump.</summary>
    InfusionSite,

    Sensor,

    /// <summary>A pen or syringe injection, basal or bolus.</summary>
    Injection,
}
