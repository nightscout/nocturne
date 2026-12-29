using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

public static class TempBasalOriginExtensions
{
    /// <summary>
    /// The delivery origin a temp basal's origin charts and nets as. A superbolus is the user's doing and never the
    /// algorithm's, so it reads as <see cref="BasalDeliveryOrigin.Manual"/>.
    /// </summary>
    public static BasalDeliveryOrigin ToDeliveryOrigin(this TempBasalOrigin origin) => origin switch
    {
        TempBasalOrigin.Algorithm => BasalDeliveryOrigin.Algorithm,
        TempBasalOrigin.Scheduled => BasalDeliveryOrigin.Scheduled,
        TempBasalOrigin.Manual => BasalDeliveryOrigin.Manual,
        TempBasalOrigin.Suspended => BasalDeliveryOrigin.Suspended,
        TempBasalOrigin.Inferred => BasalDeliveryOrigin.Inferred,
        TempBasalOrigin.ExtendedBolus => BasalDeliveryOrigin.ExtendedBolus,
        TempBasalOrigin.Superbolus => BasalDeliveryOrigin.Manual,
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
    };

    /// <summary>
    /// The rate the pump delivered in U/h, or null when it is unknown. A suspended temp basal delivered nothing,
    /// whatever rate it carries, and a stored rate past <see cref="ValueLimits.InsulinUnits"/> is unknown.
    /// </summary>
    public static double? DeliveredRate(this TempBasal temp) =>
        temp.Origin == TempBasalOrigin.Suspended ? 0 : temp.Rate.OrUnknown(ValueLimits.InsulinUnits);
}
