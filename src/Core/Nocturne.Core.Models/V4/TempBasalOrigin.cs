namespace Nocturne.Core.Models.V4;

/// <summary>
/// Indicates how a <see cref="TempBasal"/> was initiated or determined.
/// </summary>
/// <seealso cref="TempBasal"/>
/// <seealso cref="ApsSnapshot"/>
public enum TempBasalOrigin
{
    /// <summary>Temp basal was set automatically by an AID algorithm (e.g., OpenAPS, Loop, AAPS).</summary>
    Algorithm,

    /// <summary>Basal rate is running as-scheduled (no temp basal override active).</summary>
    Scheduled,

    /// <summary>Temp basal was set manually by the user.</summary>
    Manual,

    /// <summary>Pump delivery is suspended (zero basal).</summary>
    Suspended,

    /// <summary>Temp basal was inferred from pump history rather than directly reported.</summary>
    Inferred,

    /// <summary>
    /// An extended bolus a pump without native extended boluses delivers as a temp basal (AAPS
    /// <c>FAKE_EXTENDED</c>). Its rate is the schedule plus the bolus, and the part above the schedule is bolus insulin.
    /// </summary>
    ExtendedBolus,

    /// <summary>A zero temp basal the user runs in place of the basal after a bolus (AAPS <c>SUPERBOLUS</c>), not the algorithm's.</summary>
    Superbolus
}
