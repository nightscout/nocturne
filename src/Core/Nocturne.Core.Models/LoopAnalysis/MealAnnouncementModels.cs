using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.LoopAnalysis;

/// <summary>How a range's meals reached the loop, read off its logged meals per day.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MealAnnouncementStyle>))]
public enum MealAnnouncementStyle
{
    /// <summary>Most meals are logged with carbs.</summary>
    Announced,

    /// <summary>Some meals are logged with carbs, and many are not.</summary>
    Partial,

    /// <summary>Meals are almost never logged with carbs: the loop meets them by glucose alone.</summary>
    Unannounced,
}

/// <summary>
/// The logged meals and the meal-like rises with no logged carbs in a range's analysed time, as
/// <c>MealAnnouncement.Profile</c> counts them.
/// </summary>
public sealed class MealAnnouncementProfile
{
    /// <summary>Carb entries within 30 minutes of a meal's first entry taken as one meal, kept at 10 g or more.</summary>
    public int LoggedMeals { get; init; }

    /// <summary>
    /// Meal-like glucose rises no carb entry announced (<c>UnannouncedRises</c>). Settings evidence
    /// counts every one; Meals and events counts only those the loop answered with extra insulin when
    /// <see cref="EventResponseDefinition.RequireCorroboration"/> is set.
    /// </summary>
    public int UnannouncedRises { get; init; }

    /// <summary>
    /// Of <see cref="UnannouncedRises"/>, those with a manual bolus from 60 minutes before the rise
    /// starts to 15 minutes after it.
    /// </summary>
    public int UnannouncedRisesWithManualBolus { get; init; }

    /// <summary>The analysed time, in days.</summary>
    public double Days { get; init; }

    /// <summary>Null where less than <see cref="MealAnnouncementRules.MinimumAnalysedMs"/> is analysed.</summary>
    public double? LoggedMealsPerDay { get; init; }

    /// <summary>Null where less than <see cref="MealAnnouncementRules.MinimumAnalysedMs"/> is analysed.</summary>
    public double? UnannouncedRisesPerDay { get; init; }

    /// <summary>Null where less than <see cref="MealAnnouncementRules.MinimumAnalysedMs"/> is analysed.</summary>
    public MealAnnouncementStyle? Style { get; init; }
}

/// <summary>The thresholds behind <see cref="MealAnnouncementProfile"/>, for the copy that names them; milliseconds and mg/dL.</summary>
public class MealAnnouncementRules
{
    /// <summary>Carb entries this close to a meal's first entry are part of the meal.</summary>
    public long MealMergeMs { get; set; }

    public double MinimumMealGrams { get; set; }

    public long BolusBeforeRiseMs { get; set; }

    public long BolusAfterRiseMs { get; set; }

    /// <summary>The least analysed time the per-day rates and the style are given for.</summary>
    public long MinimumAnalysedMs { get; set; }

    /// <summary>How long glucose must hold steady before a rise.</summary>
    public long StableMs { get; set; }

    /// <summary>How far above that level glucose must climb, within <see cref="RiseWindowMs"/>.</summary>
    public double RiseMgdl { get; set; }

    public long RiseWindowMs { get; set; }

    /// <summary>How long before a rise starts a carb entry makes it announced.</summary>
    public long CarbsBeforeMs { get; set; }

    /// <summary>How long after a rise starts a carb entry makes it announced.</summary>
    public long CarbsAfterMs { get; set; }
}
