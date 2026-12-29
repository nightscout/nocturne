using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// The one rule that a V4 record carries a timestamp, and the one message that says so.
/// </summary>
/// <remarks>
/// A request body that omits the timestamp binds to the default value, so default is what "missing" means. A time in
/// Unix milliseconds is nullable in the request for the same reason: 0 is 1970, which is a time.
/// </remarks>
public static class TimestampRule
{
    /// <summary>The message every V4 endpoint answers a missing timestamp with.</summary>
    public const string Message = "Timestamp is required";

    /// <summary>Whether the timestamp was left unset.</summary>
    public static bool IsMissing(DateTimeOffset timestamp) => timestamp == default;

    /// <inheritdoc cref="IsMissing(DateTimeOffset)"/>
    public static bool IsMissing(DateTime timestamp) => timestamp == default;

    /// <summary>Refuses a timestamp left out or outside <see cref="IsInCalendar(int)"/>.</summary>
    public static IRuleBuilderOptions<T, DateTimeOffset> TimestampRequired<T>(this IRuleBuilder<T, DateTimeOffset> rule)
        => rule.Must(timestamp => !IsMissing(timestamp)).WithMessage(Message)
            .Must(timestamp => IsMissing(timestamp) || IsInCalendar(timestamp.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="TimestampRequired{T}(IRuleBuilder{T, DateTimeOffset})"/>
    public static IRuleBuilderOptions<T, DateTime> TimestampRequired<T>(this IRuleBuilder<T, DateTime> rule)
        => rule.Must(timestamp => !IsMissing(timestamp)).WithMessage(Message)
            .Must(timestamp => IsMissing(timestamp) || IsInCalendar(timestamp.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="TimestampRequired{T}(IRuleBuilder{T, DateTimeOffset})"/>
    public static IRuleBuilderOptions<T, long?> TimestampRequired<T>(this IRuleBuilder<T, long?> rule)
        => rule.Must(mills => mills is not null).WithMessage(Message).WithinCalendar();

    /// <summary>
    /// Whether a date is from 1900 to 2200. A time zone, a lifespan or a chart window can be added to any date
    /// in between; near the first and the last date there is, that sum is no date.
    /// </summary>
    public static bool IsInCalendar(int year) => year is >= 1900 and <= 2200;

    /// <summary>What a date outside <see cref="IsInCalendar(int)"/> is refused with, after its name.</summary>
    public const string CalendarMessage = "must be from 1900 to 2200";

    /// <summary>Refuses a date outside <see cref="IsInCalendar(int)"/>; one left out passes.</summary>
    public static IRuleBuilderOptions<T, DateTime?> WithinCalendar<T>(this IRuleBuilder<T, DateTime?> rule)
        => rule.Must(date => date is null || IsInCalendar(date.Value.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="WithinCalendar{T}(IRuleBuilder{T, DateTime?})"/>
    public static IRuleBuilderOptions<T, DateTimeOffset?> WithinCalendar<T>(this IRuleBuilder<T, DateTimeOffset?> rule)
        => rule.Must(date => date is null || IsInCalendar(date.Value.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <summary>As <see cref="WithinCalendar{T}(IRuleBuilder{T, DateTime?})"/>; a date not sent, which reads as the default one, passes.</summary>
    public static IRuleBuilderOptions<T, DateTimeOffset> WithinCalendar<T>(this IRuleBuilder<T, DateTimeOffset> rule)
        => rule.Must(date => IsMissing(date) || IsInCalendar(date.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="WithinCalendar{T}(IRuleBuilder{T, DateTime?})"/>
    public static IRuleBuilderOptions<T, DateOnly?> WithinCalendar<T>(this IRuleBuilder<T, DateOnly?> rule)
        => rule.Must(date => date is null || IsInCalendar(date.Value.Year)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <summary>Refuses Unix milliseconds outside <see cref="IsInCalendar(int)"/>, which may be no date at all.</summary>
    public static IRuleBuilderOptions<T, long> WithinCalendar<T>(this IRuleBuilder<T, long> rule)
        => rule.Must(IsInCalendar).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="WithinCalendar{T}(IRuleBuilder{T, long})"/>
    public static IRuleBuilderOptions<T, long?> WithinCalendar<T>(this IRuleBuilder<T, long?> rule)
        => rule.Must(mills => mills is null || IsInCalendar(mills.Value)).WithMessage("{PropertyName} " + CalendarMessage);

    /// <inheritdoc cref="IsInCalendar(int)"/>
    public static bool IsInCalendar(long mills)
        => mills > DateTime.UnixEpoch.AddYears(-70).ToMills() && mills < DateTime.UnixEpoch.AddYears(231).ToMills();

    /// <summary>
    /// Refuses a record of what a device was doing dated past <see cref="FutureDatedReadings.Margin"/>, which would
    /// stay its newest state until that date.
    /// </summary>
    public static IRuleBuilderOptions<T, DateTimeOffset> NotFutureDated<T>(
        this IRuleBuilder<T, DateTimeOffset> rule, TimeProvider time)
        => rule.Must(timestamp => !FutureDatedReadings.IsRefused(timestamp, time.GetUtcNow()))
            .WithMessage(FutureDatedReadings.Message);

    /// <summary>A 400 whose detail is <see cref="Message"/>, for a check an action makes itself.</summary>
    public static ObjectResult TimestampRequiredProblem(this ControllerBase controller)
        => controller.BadRequestProblem(Message);
}
