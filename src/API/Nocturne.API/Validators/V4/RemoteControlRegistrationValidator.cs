using System.Text.Json;
using FluentValidation;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates the <see cref="RemoteControlRegistration"/> body of the V4 remote-control endpoint: the
/// provenance caps of <see cref="RecordColumnRules"/>, the string columns at their lengths, edit limits a
/// caregiver app can build an editor from, scheduled switches as Trio and LoopFollow run them, and a cap on
/// every list and bag, since the whole registration is served on every legacy profile read and broadcast.
/// </summary>
/// <seealso cref="Controllers.V4.Profiles.RemoteControlRegistrationsController"/>
public class RemoteControlRegistrationValidator : AbstractValidator<RemoteControlRegistration>
{
    /// <summary>
    /// Room past the 14 starts Trio and Loop allow today (<c>ScheduledProfileSwitch.maxCount</c>,
    /// <c>ScheduledProfileSwitches.maximumCount</c>), so raising theirs does not lose the token with the list.
    /// </summary>
    public const int MaxScheduledSwitches = 32;

    public const int MaxRemoteCommands = 32;
    public const int MaxOverridePresets = 100;
    public const int MaxProfileFingerprints = 100;

    /// <summary>Every rate a pump in 0.01 U/h steps can deliver up to 35 U/h, with room.</summary>
    public const int MaxBasalRates = 5000;

    /// <summary>The fields of <see cref="RemoteControlRegistration.ExtraFields"/>, and of each nested part's extension data.</summary>
    public const int MaxExtraFields = 32;

    /// <summary>The longest name, id or command the registration holds.</summary>
    public const int MaxNameLength = 256;

    /// <summary>The longest JSON text of one extra field.</summary>
    public const int MaxExtraFieldLength = 4096;

    private const int SecondsPerDay = 24 * 60 * 60;

    /// <summary>The <see cref="ProfileEditLimits.Units"/> followers read.</summary>
    public static readonly IReadOnlySet<string> EditLimitUnits = new HashSet<string>(StringComparer.Ordinal) { "mg/dL", "mmol/L" };

    public RemoteControlRegistrationValidator()
    {
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DeviceToken).NotNull().MaximumLength(ColumnLengths.RemoteControlRegistration.DeviceToken);
        RuleFor(x => x.BundleIdentifier).NotNull().MaximumLength(ColumnLengths.RemoteControlRegistration.BundleIdentifier);
        RuleFor(x => x.TeamId).MaximumLength(ColumnLengths.RemoteControlRegistration.TeamId);
        RuleFor(x => x.ScheduledSwitchesFingerprint)
            .MaximumLength(ColumnLengths.RemoteControlRegistration.ScheduledSwitchesFingerprint);

        RuleFor(x => x.RemoteCommands!.Count)
            .LessThanOrEqualTo(MaxRemoteCommands)
            .OverridePropertyName(nameof(RemoteControlRegistration.RemoteCommands))
            .When(x => x.RemoteCommands is not null);
        RuleForEach(x => x.RemoteCommands).NotEmpty().MaximumLength(MaxNameLength);

        RuleFor(x => x.OverridePresets!.Count)
            .LessThanOrEqualTo(MaxOverridePresets)
            .OverridePropertyName(nameof(RemoteControlRegistration.OverridePresets))
            .When(x => x.OverridePresets is not null);
        RuleForEach(x => x.OverridePresets).NotNull().ChildRules(preset =>
        {
            // Trio sends an unnamed preset as "" (OverrideStorage), so only the length is checked.
            preset.RuleFor(p => p.Name).NotNull().MaximumLength(MaxNameLength);
            preset.RuleFor(p => p.ExtensionData).Must(fields => WithinExtraFieldCaps(fields!)).When(p => p.ExtensionData is not null)
                .WithMessage(ExtraFieldCapsMessage);
        });

        RuleFor(x => x.ProfileFingerprints!)
            .Must(fingerprints => fingerprints.Count <= MaxProfileFingerprints
                && fingerprints.All(f => f.Key.Length is > 0 and <= MaxNameLength && f.Value?.Length <= MaxNameLength))
            .WithMessage($"At most {MaxProfileFingerprints} fingerprints, each name and fingerprint 1 to {MaxNameLength} characters.")
            .OverridePropertyName(nameof(RemoteControlRegistration.ProfileFingerprints))
            .When(x => x.ProfileFingerprints is not null);

        RuleFor(x => x.ExtraFields!)
            .Must(fields => fields.Keys.All(key => !ProfileUploaderFields.IsReserved(key)))
            .WithMessage("Extra fields may not use a key a profile document names (such as store, defaultProfile, _id or deviceToken).")
            .Must(WithinExtraFieldCaps)
            .WithMessage(ExtraFieldCapsMessage)
            .OverridePropertyName(nameof(RemoteControlRegistration.ExtraFields))
            .When(x => x.ExtraFields is not null);

        RuleFor(x => x.ProfileEditLimits!).ChildRules(EditLimits)
            .OverridePropertyName(nameof(RemoteControlRegistration.ProfileEditLimits))
            .When(x => x.ProfileEditLimits is not null);

        RuleFor(x => x.ScheduledSwitches!.Count)
            .LessThanOrEqualTo(MaxScheduledSwitches)
            .OverridePropertyName(nameof(RemoteControlRegistration.ScheduledSwitches))
            .When(x => x.ScheduledSwitches is not null);
        RuleForEach(x => x.ScheduledSwitches).NotNull().ChildRules(scheduled =>
        {
            scheduled.RuleFor(s => s.Id).NotEmpty().MaximumLength(MaxNameLength);
            scheduled.RuleFor(s => s.Profile).NotEmpty().MaximumLength(MaxNameLength);
            // Every start is weekly: Trio and Loop (LoopKit ScheduledProfileSwitch) send no dated one-off start, and
            // their fingerprint writes "date=-" for every entry.
            scheduled.RuleFor(s => s.Weekday).InclusiveBetween(1, 7);
            scheduled.RuleFor(s => s.Time)
                .Must(time => time is >= 0 and < SecondsPerDay && time % 60 == 0)
                .WithMessage("Time must be a whole minute of the day, in seconds from midnight.");
            scheduled.RuleFor(s => s.ExtensionData).Must(fields => WithinExtraFieldCaps(fields!)).When(s => s.ExtensionData is not null)
                .WithMessage(ExtraFieldCapsMessage);
        });
    }

    private static readonly string ExtraFieldCapsMessage =
        $"At most {MaxExtraFields} extra fields, each key 1 to {MaxNameLength} characters and each value at most {MaxExtraFieldLength} characters of JSON.";

    /// <summary>Whether <paramref name="fields"/> stays within the caps every bag of uploader fields here has.</summary>
    internal static bool WithinExtraFieldCaps(Dictionary<string, JsonElement> fields) =>
        fields.Count <= MaxExtraFields
        && fields.All(field => field.Key.Length is > 0 and <= MaxNameLength
            && field.Value.GetRawText().Length <= MaxExtraFieldLength);

    /// <summary>
    /// Edit limits a caregiver app can build pickers from: a step that moves, a range that is not upside down, and
    /// a schedule that has room for an entry. A value left out is not checked.
    /// </summary>
    private static void EditLimits(InlineValidator<ProfileEditLimits> limits)
    {
        limits.RuleFor(l => l.Units)
            .Must(units => EditLimitUnits.Contains(units!))
            .WithMessage("Units must be mg/dL or mmol/L.")
            .When(l => l.Units is not null);
        limits.RuleFor(l => l.MaxBasal).GreaterThanOrEqualTo(0).When(l => l.MaxBasal is not null);
        limits.RuleFor(l => l.BasalMinimum).GreaterThanOrEqualTo(0).When(l => l.BasalMinimum is not null);
        limits.RuleFor(l => l.BasalRates!.Count)
            .LessThanOrEqualTo(MaxBasalRates)
            .OverridePropertyName(nameof(ProfileEditLimits.BasalRates))
            .When(l => l.BasalRates is not null);
        limits.RuleForEach(l => l.BasalRates).GreaterThanOrEqualTo(0);
        limits.RuleFor(l => l.MaxSegments).GreaterThan(0).When(l => l.MaxSegments is not null);
        limits.RuleFor(l => l.SegmentSeconds).InclusiveBetween(1, SecondsPerDay).When(l => l.SegmentSeconds is not null);
        limits.RuleFor(l => l.CarbRatio!).ChildRules(Range).When(l => l.CarbRatio is not null);
        limits.RuleFor(l => l.Sensitivity!).ChildRules(Range).When(l => l.Sensitivity is not null);
        limits.RuleFor(l => l.Target!).ChildRules(Range).When(l => l.Target is not null);
        limits.RuleFor(l => l.ExtensionData).Must(fields => WithinExtraFieldCaps(fields!)).When(l => l.ExtensionData is not null)
            .WithMessage(ExtraFieldCapsMessage);
    }

    private static void Range(InlineValidator<ProfileEditLimitRange> range)
    {
        range.RuleFor(r => r.Step).GreaterThan(0).When(r => r.Step is not null);
        range.RuleFor(r => r.Min).GreaterThanOrEqualTo(0).When(r => r.Min is not null);
        range.RuleFor(r => r.Max)
            .GreaterThanOrEqualTo(r => r.Min!.Value)
            .WithMessage("Max must be at least min.")
            .When(r => r.Max is not null && r.Min is not null);
        range.RuleFor(r => r.ExtensionData).Must(fields => WithinExtraFieldCaps(fields!)).When(r => r.ExtensionData is not null)
            .WithMessage(ExtraFieldCapsMessage);
    }
}
