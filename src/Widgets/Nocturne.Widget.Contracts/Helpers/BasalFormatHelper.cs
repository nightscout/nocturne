using Nocturne.Core.Models;
using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Widget.Contracts.Helpers;

/// <summary>
/// Formats the basal that runs now, with the labels of the web app's basal pill.
/// </summary>
public static class BasalFormatHelper
{
    /// <summary>
    /// The label and the rate (e.g. "Temp basal 1.125 U/h"), or an empty string when the basal now is unknown.
    /// It is also empty for the schedule's rate of a person whose basal is a long-acting dose: no pump delivers it.
    /// </summary>
    public static string FormatNow(SummarySnapshot? snapshot)
    {
        if (snapshot?.HeldBasal is not { } basal
            || (basal.Origin == BasalDeliveryOrigin.Inferred && snapshot.Summary.BasalInjection is not null))
        {
            return "";
        }

        var label = basal.Origin switch
        {
            BasalDeliveryOrigin.Suspended => "Suspended",
            BasalDeliveryOrigin.Algorithm or BasalDeliveryOrigin.Manual or BasalDeliveryOrigin.ExtendedBolus => "Temp basal",
            _ => "Basal",
        };
        return $"{label} {basal.Rate:0.###} U/h";
    }
}
