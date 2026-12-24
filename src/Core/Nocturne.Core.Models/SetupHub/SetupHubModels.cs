using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.SetupHub;

/// <summary>
/// An item on the setup hub. Declaration order is the order the hub lists them in.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupHubItemKey>))]
public enum SetupHubItemKey
{
    ConnectData,
    Alerts,
    Devices,
    Therapy,
    Sharing,
    About,

    /// <summary>
    /// Lasting: listed while a therapy setting that turns a calculation off is missing, gone once
    /// none is. Never stored, so it cannot be set aside.
    /// </summary>
    TherapySettingsIncomplete,
}

/// <summary>
/// Where a setup hub item stands. <see cref="Done"/> and <see cref="NotForMe"/> both resolve it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupHubItemState>))]
public enum SetupHubItemState
{
    Open,

    /// <summary>The thing the item sets up works. Never reverts.</summary>
    Done,

    /// <summary>The owner chose not to set it up. They can reopen it.</summary>
    NotForMe,
}

/// <summary>
/// A listed item. <c>CanSetAside</c> says whether the owner may mark it not for them or reopen it; a lasting
/// item cannot be, since it comes and goes with what it reports. <c>Gaps</c> holds what is missing on
/// <see cref="SetupHubItemKey.TherapySettingsIncomplete"/> and is null on every other item.
/// </summary>
public record SetupHubItem(
    SetupHubItemKey Key,
    SetupHubItemState State,
    bool CanSetAside,
    IReadOnlyList<TherapySettingGap>? Gaps = null);

/// <summary>A missing therapy setting and the places that show a calculation it turns off.</summary>
public record TherapySettingGap(MissingTherapySetting Setting, IReadOnlyList<TherapyCalculation> TurnsOff)
{
    /// <param name="setting">The missing setting.</param>
    /// <param name="hasCarbs">
    /// The tenant recorded carbs in the window. Without carbs on board, carbs on board is a known zero, so a
    /// missing insulin action time turns off only insulin on board.
    /// </param>
    /// <param name="loopUploadsIob">The loop uploads its own insulin on board, which the widget shows in place of a calculated one.</param>
    /// <param name="loopUploadsCob">The loop uploads its own carbs on board, likewise.</param>
    public static TherapySettingGap Of(
        MissingTherapySetting setting, bool hasCarbs, bool loopUploadsIob, bool loopUploadsCob)
    {
        List<TherapyCalculation> insulin = [TherapyCalculation.InsulinOnBoardChart, TherapyCalculation.InsulinOnBoardRetrospective];
        if (!loopUploadsIob)
            insulin.Add(TherapyCalculation.InsulinOnBoardWidget);
        List<TherapyCalculation> carbs = [TherapyCalculation.CarbsOnBoardChart, TherapyCalculation.CarbsOnBoardRetrospective];
        if (!loopUploadsCob)
            carbs.Add(TherapyCalculation.CarbsOnBoardWidget);

        return new(setting, setting switch
        {
            MissingTherapySetting.InsulinActionTime => hasCarbs
                ? [.. insulin, .. carbs, .. CompressionLows(loopUploadsIob && loopUploadsCob)]
                : [.. insulin, .. CompressionLows(loopUploadsIob)],
            MissingTherapySetting.CarbRatio or MissingTherapySetting.AbsorptionRate => [.. carbs, .. CompressionLows(loopUploadsCob)],
            MissingTherapySetting.Sensitivity => [TherapyCalculation.Forecast, TherapyCalculation.CompressionLowDetection],
            _ => [],
        });
    }

    /// <summary>The detection judges a low by the insulin and carbs on board, and one the loop uploads needs no setting.</summary>
    private static IReadOnlyList<TherapyCalculation> CompressionLows(bool loopUploadsThem) =>
        loopUploadsThem ? [] : [TherapyCalculation.CompressionLowDetection];
}

/// <param name="Items">The items listed for this tenant, in hub order.</param>
/// <param name="Revision">
/// Identifies the hub's listed items and their states; any change to either changes it.
/// </param>
/// <param name="ShowStrip">
/// Whether the dashboard offers the hub: the tenant finished the new onboarding core or has
/// <see cref="SetupHubItemKey.TherapySettingsIncomplete"/> listed, something is still open, and the
/// strip was not dismissed at this <paramref name="Revision"/>.
/// </param>
/// <param name="Handover">
/// Set for a tenant a helper set up for someone else, before and after it is handed over; null for
/// every other tenant.
/// </param>
public record SetupHubStatus(
    IReadOnlyList<SetupHubItem> Items,
    int ResolvedCount,
    int OpenCount,
    int TotalCount,
    string Revision,
    bool ShowStrip,
    SetupHubHandover? Handover);

/// <summary>
/// Where a handover stands. The helper is the onboarder, the tenant's first person member, and
/// stays the helper whatever roles they hold later.
/// </summary>
/// <param name="RecipientJoined">Someone other than the helper owns the tenant.</param>
/// <param name="RecipientAnswered">The recipient has said who the tenant is for, replacing the helper's answer.</param>
/// <param name="CanStepDown">The caller is the helper, still an owner, and the recipient has joined.</param>
public record SetupHubHandover(
    string HelperName,
    bool CallerIsHelper,
    bool RecipientJoined,
    bool RecipientAnswered,
    bool CanStepDown);
