using FluentValidation;
using Nocturne.API.Controllers.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="UpsertTimezoneEntryRequest"/>: a timezone the zone history can read, and a
/// start from 1900 to 2200, or the first instant for an entry that covers all history before the
/// others.
/// </summary>
/// <seealso cref="TimezoneTimelineController"/>
public class UpsertTimezoneEntryRequestValidator : AbstractValidator<UpsertTimezoneEntryRequest>
{
    public UpsertTimezoneEntryRequestValidator()
    {
        RuleFor(x => x.Timezone)
            .MaximumLength(ColumnLengths.TimezoneTimeline.Timezone)
            .Must(id => TimeZoneHelper.TryGetTimeZoneInfoFromId(id, out _))
            .WithMessage("Timezone must name a time zone.");
        RuleFor(x => x.EffectiveFrom)
            .Must(from => from == DateTime.MinValue || from.Year is >= 1900 and <= 2200)
            .WithMessage("EffectiveFrom must be from 1900 to 2200.");
    }
}
