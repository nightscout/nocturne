namespace Nocturne.API.Services.AidConfigurations;

/// <summary>
/// The AAPS preferences the configuration history keeps, by the name AAPS stores them under. AAPS syncs every
/// preference it shares between phones; only these change dosing, and a name not listed is not copied.
/// </summary>
/// <remarks>
/// The names are the keys of <c>core/keys</c> in the AAPS source (3.4.2.6 and 4.0.1). AAPS 4.0 sends those whose key
/// has a cold <c>SyncSpec</c>, AAPS 3.4 the few that the <c>configuration()</c> of its running plugins names. The JSON
/// documents AAPS syncs beside them are not kept. A profile switch says which profile and insulin ran, but nothing here
/// says which automations, scenes, temporary target presets or quick bolus entries a person had.
/// </remarks>
internal static class AapsTherapyPreferences
{
    public static readonly IReadOnlyList<string> Names =
    [
        // On: AAPS runs many of the settings below at its own default, and still sends what the person set
        "simple_mode",

        // Limits
        "age",
        "treatmentssafety_maxbolus",
        "treatmentssafety_maxcarbs",
        "openapsma_max_basal",
        "openapsma_max_iob",
        "openapsmb_max_iob",
        "openapsama_max_daily_safety_multiplier",
        "openapsama_current_basal_safety_multiplier",
        "lgsThreshold",

        // Super micro boluses and unannounced meals
        "use_smb",
        "use_uam",
        "enableSMB_always",
        "enableSMB_with_COB",
        "enableSMB_after_carbs",
        "enableSMB_with_temptarget",
        "enableSMB_with_high_temptarget",
        "Enable alternative activation of SMB always",
        "smbinterval",
        "smbmaxminutes",
        "uamsmbmaxminutes",
        "carbsReqThreshold",

        // Sensitivity
        "autosens_max",
        "autosens_min",
        "openapsama_useautosens",
        "openapsama_autosens_period",
        "autosens_adjust_targets",
        "sensitivity_raises_target",
        "resistance_lowers_target",
        "high_temptarget_raises_sensitivity",
        "low_temptarget_lowers_sensitivity",
        "half_basal_exercise_target",
        "use_dynamic_sensitivity",
        "dynisf_adjust_sensitivity",
        "DynISFAdjust",

        // Autoisf
        "openapsama_enable_autoISF",
        "autoISF_min",
        "autoISF_max",
        "bgAccel_ISF_weight",
        "bgBrake_ISF_weight",
        "lower_ISFrange_weight",
        "higher_ISFrange_weight",
        "pp_ISF_weight",
        "dura_ISF_weight",
        "iob_threshold_percent",
        "openapsama_smb_delivery_ratio",
        "openapsama_smb_delivery_ratio_min",
        "openapsama_smb_delivery_ratio_max",
        "openapsama_smb_delivery_ratio_bg_range",
        "openapsama_smb_max_range_extension",

        // Carbs and insulin action
        "always_use_shortavg",
        "openapsama_min_5m_carbimpact",
        "openaps_smb_min_5m_carbimpact",
        "bolussnooze_dia_divisor",
        "absorption_cutoff",
        "absorption_maxtime",
        "insulin_oref_peak",

        // Bolus calculator
        "boluswizard_percentage",
        "key_reset_boluswizard_percentage_time",

        // The readings the loop doses from
        "active_plugin_calibration",
    ];
}
