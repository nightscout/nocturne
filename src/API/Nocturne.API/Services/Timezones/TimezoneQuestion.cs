using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.API.Services.Timezones;

/// <summary>What the timezone history has to ask a person about the zone it starts with.</summary>
/// <param name="EntryId">The entry whose zone is in question.</param>
/// <param name="IsGuess">
/// Whether a source could not tell two zones apart and one was stored. When false, the zone is not the one the
/// person's settings name.
/// </param>
/// <param name="Choices">
/// The zones to choose from: the stored one, then that of the person's settings when they name one, then the other
/// zone of a guess.
/// </param>
public sealed record TimezoneQuestion(Guid EntryId, bool IsGuess, IReadOnlyList<string> Choices)
{
    /// <summary>The question about these entries, or null when there is none.</summary>
    /// <remarks>
    /// Only the first entry, which covers all time before the others, was ever stored without a person. Later entries
    /// are moves and trips a person added, so a history that has them can differ from the settings and be right; only a
    /// guess is still asked about then. Zones whose clocks agree (Sydney and Melbourne) are one answer.
    /// </remarks>
    public static TimezoneQuestion? Of(IReadOnlyList<TimezoneTimelineEntry> entries, string? setupTimezone, DateTimeOffset now)
    {
        if (entries.FirstOrDefault(e => e.EffectiveFrom == DateTime.MinValue) is not { } origin)
            return null;

        var setup = TimeZoneHelper.ToPlaceIanaIdOrNull(setupTimezone);
        if (setup is not null && SameClock(setup, origin.Timezone, now))
            return null;

        var isGuess = origin.AlternativeTimezone is not null;
        if (!isGuess && (setup is null || entries.Count > 1))
            return null;

        List<string> choices = [origin.Timezone];
        if (setup is not null)
            choices.Add(setup);
        if (origin.AlternativeTimezone is { } alternative && (setup is null || !SameClock(setup, alternative, now)))
            choices.Add(alternative);

        return new TimezoneQuestion(origin.Id, isGuess, choices);
    }

    private static bool SameClock(string first, string second, DateTimeOffset now) =>
        TimeZoneHelper.SameClock(
            TimeZoneHelper.GetTimeZoneInfoFromId(first), TimeZoneHelper.GetTimeZoneInfoFromId(second), now.ToUnixTimeMilliseconds());
}
