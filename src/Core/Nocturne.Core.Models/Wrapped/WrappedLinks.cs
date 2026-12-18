using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Wrapped;

/// <summary>What a public year-in-review link serves.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedLinkKind>))]
public enum WrappedLinkKind
{
    /// <summary>The whole story, played by the public player.</summary>
    [EnumMember(Value = "story"), JsonStringEnumMemberName("story")] Story,

    /// <summary>One slide's card, as an image with its words.</summary>
    [EnumMember(Value = "card"), JsonStringEnumMemberName("card")] Card,
}

/// <summary>
/// An image a link stores. The browser renders both and uploads them when the link is made; the
/// 9:16 story card is never uploaded.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedCardFormat>))]
public enum WrappedCardFormat
{
    /// <summary>The 4:5 card, a 1080x1350 PNG, served at <c>/{token}/card.png</c>.</summary>
    [EnumMember(Value = "card"), JsonStringEnumMemberName("card")] Card,

    /// <summary>The link preview (<c>og:image</c>), a 1200x630 PNG, served at <c>/{token}/preview.png</c>.</summary>
    [EnumMember(Value = "preview"), JsonStringEnumMemberName("preview")] Preview,
}

/// <summary>
/// One of the tenant's public year-in-review links, as its owners see it. A link stays in the list
/// (<see cref="RevokedAt"/>) for 30 days after it is revoked or expires.
/// </summary>
public sealed class WrappedLinkDto
{
    public Guid Id { get; init; }

    public WrappedLinkKind Kind { get; init; }

    /// <summary>The Wrapped year the link's story covers.</summary>
    public int Year { get; init; }

    /// <summary>The slide a <see cref="WrappedLinkKind.Card"/> link shows; null for a story link.</summary>
    public WrappedSlideKind? SlideKind { get; init; }

    /// <summary>The snapshot covers the whole period; false for one made while its period was still running.</summary>
    public bool Final { get; init; }

    /// <summary>
    /// The public page, <c>https://wrapped.{baseDomain}/{token}</c>. A create response always carries it. In the
    /// list it is set only on the caller's own links (<see cref="IsMine"/>), since it is the bearer of the link:
    /// null for another person's link, for one that is revoked or expired, when the instance stores no copy of the
    /// token (no secret encryption configured).
    /// </summary>
    public string? Url { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the link stops working: 1 February 00:00 in the tenant's timezone, after the window closes.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    /// The day the link stops working, <see cref="ExpiresAt"/> in the tenant's timezone (UTC without one). It is
    /// earlier than 1 February when the maker's access ends sooner.
    /// </summary>
    public DateOnly EndsOn { get; init; }

    /// <summary>When the link stopped working, deleted or at <see cref="ExpiresAt"/>; null while it works.</summary>
    public DateTimeOffset? RevokedAt { get; init; }

    /// <summary>The link stopped working at <see cref="ExpiresAt"/>, not because someone deleted it.</summary>
    public bool Expired { get; init; }

    /// <summary>The display name of the person who made the link; null when they have none.</summary>
    public string? CreatedByName { get; init; }

    /// <summary>The public page shows a call to action with the operator's referral link.</summary>
    public bool HasReferral { get; init; }

    /// <summary>The caller made the link. A create response is always the caller's own.</summary>
    public bool IsMine { get; init; }
}

/// <summary>Every public year-in-review link of the tenant, newest first, whoever made it.</summary>
public sealed class WrappedLinkList
{
    public IReadOnlyList<WrappedLinkDto> Links { get; init; } = [];

    /// <summary>
    /// Null when the caller may make a link; else the problem a create would get from the caller alone, before any
    /// upload: <see cref="WrappedLinkProblem.PublicShare"/>,
    /// <see cref="WrappedLinkProblem.DemoMember"/>, <see cref="WrappedLinkProblem.AccessFromTeam"/>,
    /// <see cref="WrappedLinkProblem.AccessEnds"/>, <see cref="WrappedLinkProblem.HistoryLimited"/>,
    /// <see cref="WrappedLinkProblem.MissingScope"/> or <see cref="WrappedLinkProblem.NoGlucoseAccess"/>. A create
    /// can still be refused for the story itself.
    /// </summary>
    public WrappedLinkProblem? CreateRefusal { get; init; }
}

/// <summary>
/// What a link would store if the caller made it now, composed exactly as a create composes it, for the browser to
/// draw the link's two images from: never from the story the caller sees, which may hold names and data they may
/// not give. Either <see cref="Refusal"/> is set, or <see cref="Story"/> is, and <see cref="Card"/> too for a card.
/// </summary>
public sealed class WrappedLinkSnapshot
{
    /// <summary>
    /// The stripped story: what a story link stores, and the story a card link's slide is cut from. Its slides are
    /// the only ones a link can be made to.
    /// </summary>
    public WrappedStory? Story { get; init; }

    /// <summary>What a card link stores; null for a story link.</summary>
    public WrappedPublicCard? Card { get; init; }

    /// <summary>Why a create would be refused; null when the caller may make the link.</summary>
    public WrappedLinkProblem? Refusal { get; init; }
}

/// <summary>
/// What a public link serves: a frozen snapshot the server composed and stripped when the link was made. It
/// never carries live data, the person's name, the site's slug or the tenant's timezone. Exactly one of
/// <see cref="Story"/> and <see cref="Card"/> is set, the one <see cref="Kind"/> names.
/// </summary>
public sealed class WrappedPublicLink
{
    public WrappedLinkKind Kind { get; init; }

    /// <summary>
    /// The version of the snapshot's shape, starting at 1. A player that does not know the version shows the
    /// link as not working rather than guessing at the shape.
    /// </summary>
    public int FormatVersion { get; init; }

    public int Year { get; init; }

    /// <summary>The snapshot covers the whole period; false for one made while its period was still running.</summary>
    public bool Final { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    /// The stripped story of a <see cref="WrappedLinkKind.Story"/> link; null for a card. Its
    /// <see cref="WrappedStory.TimeZone"/> and <see cref="WrappedStory.Reason"/> are null, it has no time-zones
    /// slide, and its crew slide carries counts only.
    /// </summary>
    public WrappedStory? Story { get; init; }

    /// <summary>The card of a <see cref="WrappedLinkKind.Card"/> link; null for a story.</summary>
    public WrappedPublicCard? Card { get; init; }

    /// <summary>
    /// The operator's referral link for the tenant, taken when the link was made; null when the instance has no
    /// referral webhook or the webhook gave none, and then the page shows no call to action.
    /// </summary>
    public string? ReferralLink { get; init; }
}

/// <summary>
/// One slide of a story with only what its card's words need. It holds no dots, no days and no other slide, so a
/// card link cannot reveal the story.
/// </summary>
public sealed class WrappedPublicCard
{
    public int Year { get; init; }

    public WrappedUnit Unit { get; init; }

    /// <inheritdoc cref="WrappedStory.Hour12"/>
    public bool? Hour12 { get; init; }

    public double RangeLowMgdl { get; init; }

    public double RangeHighMgdl { get; init; }

    /// <summary>The number of days the story covers, <see cref="WrappedStory.From"/> to <see cref="WrappedStory.To"/>.</summary>
    public int DayCount { get; init; }

    /// <summary>The stripped slide, taken from the story the server composed, never from the request.</summary>
    public required WrappedSlide Slide { get; init; }
}

/// <summary>
/// The <see cref="WrappedLinkProblemCodes"/> as an enum whose JSON names are the codes, so the generated client
/// carries them; the endpoints answer with the string constants.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedLinkProblem>))]
public enum WrappedLinkProblem
{
    [EnumMember(Value = WrappedLinkProblemCodes.NotInWindow), JsonStringEnumMemberName(WrappedLinkProblemCodes.NotInWindow)] NotInWindow,
    [EnumMember(Value = WrappedLinkProblemCodes.NotEnoughData), JsonStringEnumMemberName(WrappedLinkProblemCodes.NotEnoughData)] NotEnoughData,
    [EnumMember(Value = WrappedLinkProblemCodes.HistoryLimited), JsonStringEnumMemberName(WrappedLinkProblemCodes.HistoryLimited)] HistoryLimited,
    [EnumMember(Value = WrappedLinkProblemCodes.PublicShare), JsonStringEnumMemberName(WrappedLinkProblemCodes.PublicShare)] PublicShare,
    [EnumMember(Value = WrappedLinkProblemCodes.NoGlucoseAccess), JsonStringEnumMemberName(WrappedLinkProblemCodes.NoGlucoseAccess)] NoGlucoseAccess,
    [EnumMember(Value = WrappedLinkProblemCodes.NoTimeZone), JsonStringEnumMemberName(WrappedLinkProblemCodes.NoTimeZone)] NoTimeZone,
    [EnumMember(Value = WrappedLinkProblemCodes.TooManyLinks), JsonStringEnumMemberName(WrappedLinkProblemCodes.TooManyLinks)] TooManyLinks,
    [EnumMember(Value = WrappedLinkProblemCodes.SlideNotInStory), JsonStringEnumMemberName(WrappedLinkProblemCodes.SlideNotInStory)] SlideNotInStory,
    [EnumMember(Value = WrappedLinkProblemCodes.InvalidImage), JsonStringEnumMemberName(WrappedLinkProblemCodes.InvalidImage)] InvalidImage,
    [EnumMember(Value = WrappedLinkProblemCodes.SnapshotTooLarge), JsonStringEnumMemberName(WrappedLinkProblemCodes.SnapshotTooLarge)] SnapshotTooLarge,
    [EnumMember(Value = WrappedLinkProblemCodes.AccessEnds), JsonStringEnumMemberName(WrappedLinkProblemCodes.AccessEnds)] AccessEnds,
    [EnumMember(Value = WrappedLinkProblemCodes.DemoMember), JsonStringEnumMemberName(WrappedLinkProblemCodes.DemoMember)] DemoMember,
    [EnumMember(Value = WrappedLinkProblemCodes.AccessFromTeam), JsonStringEnumMemberName(WrappedLinkProblemCodes.AccessFromTeam)] AccessFromTeam,
    [EnumMember(Value = WrappedLinkProblemCodes.MissingScope), JsonStringEnumMemberName(WrappedLinkProblemCodes.MissingScope)] MissingScope,
}

/// <summary>
/// The <c>code</c> of a problem response from the link endpoints. A refusal that comes from the story itself
/// carries the code of its <see cref="WrappedUnavailableReason"/> (<see cref="Of"/>).
/// </summary>
public static class WrappedLinkProblemCodes
{
    public const string NotInWindow = "wrapped_not_in_window";
    public const string NotEnoughData = "wrapped_not_enough_data";
    public const string HistoryLimited = "wrapped_history_limited";
    public const string PublicShare = "wrapped_public_share";
    public const string NoGlucoseAccess = "wrapped_no_glucose_access";
    public const string NoTimeZone = "wrapped_no_time_zone";

    /// <summary>The tenant has 100 links that work, the most it may hold.</summary>
    public const string TooManyLinks = "wrapped_too_many_links";

    /// <summary>The caller's story has no slide of the asked kind, or that kind is never made public.</summary>
    public const string SlideNotInStory = "wrapped_slide_not_in_story";

    /// <summary>An upload is not a PNG of its format's exact size, or is too large.</summary>
    public const string InvalidImage = "wrapped_invalid_image";

    /// <summary>The composed snapshot is larger than the limit for one link.</summary>
    public const string SnapshotTooLarge = "wrapped_snapshot_too_large";

    /// <summary>The caller's access ends on a date, and a public link carries none, so it could outlast them.</summary>
    public const string AccessEnds = "wrapped_link_access_ends";

    /// <summary>
    /// The caller is a demo tenant's shared visitor account, which stands for no one. Only in
    /// <see cref="WrappedLinkList.CreateRefusal"/>: a create by it is refused before the action with a bare 403.
    /// </summary>
    public const string DemoMember = "wrapped_demo_member";

    /// <summary>The shared refusal of anything a caller whose access comes only from a team gives.</summary>
    public const string AccessFromTeam = "caller_access_from_team";

    /// <summary>The shared refusal of a caller without a scope the action needs: here, reports read.</summary>
    public const string MissingScope = "missing_scope";

    private static readonly IReadOnlyDictionary<string, WrappedLinkProblem> Problems =
        Enum.GetValues<WrappedLinkProblem>().ToDictionary(
            p => typeof(WrappedLinkProblem).GetField(p.ToString())!
                .GetCustomAttributes(typeof(JsonStringEnumMemberNameAttribute), false)
                .Cast<JsonStringEnumMemberNameAttribute>().Single().Name,
            p => p);

    /// <summary>The problem whose code is <paramref name="code"/>.</summary>
    public static WrappedLinkProblem ProblemOf(string code) => Problems[code];

    /// <summary>The problem code of <paramref name="reason"/>.</summary>
    public static string Of(WrappedUnavailableReason reason) => reason switch
    {
        WrappedUnavailableReason.NotInWindow => NotInWindow,
        WrappedUnavailableReason.NotEnoughData => NotEnoughData,
        WrappedUnavailableReason.HistoryLimited => HistoryLimited,
        WrappedUnavailableReason.PublicShare => PublicShare,
        WrappedUnavailableReason.NoGlucoseAccess => NoGlucoseAccess,
        WrappedUnavailableReason.NoTimeZone => NoTimeZone,
        WrappedUnavailableReason.TooManyLinks => TooManyLinks,
        WrappedUnavailableReason.SlideNotInStory => SlideNotInStory,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };
}
