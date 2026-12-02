using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// The realtime broadcast category names — the SignalR group tokens clients subscribe to via
/// <c>DataHub.Subscribe</c>. Single source of truth so the hub allowlist and the broadcasters agree.
/// </summary>
/// <remarks>
/// The four <see cref="V4"/> categories carry native V4 record shapes (with a <c>recordType</c>
/// discriminator) and are additive: the six legacy <see cref="V1"/> collections — which the Node
/// socket.io bridge subscribes to — keep their own broadcasts untouched. <c>care</c> is the
/// treatment-family category, named distinctly so it never collides with the v1 <c>treatments</c> group.
/// </remarks>
public static class RealtimeCategories
{
    // Legacy v1 collections (projected shapes; the socket.io bridge subscribes to these).
    public const string Entries = "entries";
    public const string Treatments = "treatments";
    public const string DeviceStatus = "devicestatus";
    public const string Profiles = "profiles";

    /// <summary>
    /// The v3 settings collection. AAPS client control travels through it: a paired client writes a
    /// command document and the master acts on the <c>create</c>/<c>update</c> event, never polling.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout sends these events to any <c>api:settings:read</c> holder. Each
    /// event carries the whole document as it is written, pairing secrets included, so receiving
    /// them is listing the collection and needs <see cref="Scope.SettingsAdmin"/>, as the v3
    /// settings search does.
    /// </remarks>
    public const string Settings = "settings";

    /// <summary>The food catalog, which upstream spells singular and AAPS subscribes to as <c>foods</c>.</summary>
    public const string Food = "food";

    // Native V4 categories (record shapes + recordType discriminator).
    public const string Glucose = "glucose";
    public const string Care = "care";
    public const string Device = "device";
    public const string Therapy = "therapy";

    /// <summary>The legacy v1 collection names.</summary>
    public static readonly string[] V1 = [Entries, Treatments, DeviceStatus, Profiles, Settings, Food];

    /// <summary>The native V4 category names.</summary>
    public static readonly string[] V4 = [Glucose, Care, Device, Therapy];

    /// <summary>Every subscribable category (v1 + V4) — the <c>DataHub.Subscribe</c> allowlist.</summary>
    public static readonly string[] All = [.. V1, .. V4];

    /// <summary>
    /// The OAuth read scope governing each category. Security-critical: a subscriber joins a
    /// category's broadcast group only when its credential satisfies the scope listed here, and the
    /// broadcasts carry the records themselves. A category absent from this map cannot be subscribed
    /// to at all (fail-closed), so a new category must be classified here to become reachable.
    /// </summary>
    /// <remarks>
    /// The vocabulary is the OAuth read scopes in <see cref="Scope"/>. It is not the same set as
    /// <see cref="ShareDataCategories.GoverningScopes"/>, which covers only the share-reachable
    /// categories — <c>profiles</c>/<c>therapy</c> here answer to <see cref="Scope.TherapyRead"/>,
    /// which no share link can hold. <c>care</c> and <c>treatments</c> are the treatment family, so
    /// they answer to <see cref="Scope.TreatmentsRead"/>. <c>settings</c> answers to
    /// <see cref="Scope.SettingsAdmin"/>, for the reason on <see cref="Settings"/>.
    /// </remarks>
    public static readonly IReadOnlyDictionary<string, string> GoverningScopes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Entries] = Scope.GlucoseRead,
            [Treatments] = Scope.TreatmentsRead,
            [DeviceStatus] = Scope.DevicesRead,
            [Profiles] = Scope.TherapyRead,
            [Settings] = Scope.SettingsAdmin,
            [Food] = Scope.FoodRead,
            [Glucose] = Scope.GlucoseRead,
            [Care] = Scope.TreatmentsRead,
            [Device] = Scope.DevicesRead,
            [Therapy] = Scope.TherapyRead,
        };
}
