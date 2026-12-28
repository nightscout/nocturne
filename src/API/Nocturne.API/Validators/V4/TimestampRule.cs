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

    /// <summary>Adds the rule to a validator.</summary>
    public static IRuleBuilderOptions<T, DateTimeOffset> TimestampRequired<T>(this IRuleBuilder<T, DateTimeOffset> rule)
        => rule.Must(timestamp => !IsMissing(timestamp)).WithMessage(Message);

    /// <inheritdoc cref="TimestampRequired{T}(IRuleBuilder{T, DateTimeOffset})"/>
    public static IRuleBuilderOptions<T, DateTime> TimestampRequired<T>(this IRuleBuilder<T, DateTime> rule)
        => rule.Must(timestamp => !IsMissing(timestamp)).WithMessage(Message);

    /// <inheritdoc cref="TimestampRequired{T}(IRuleBuilder{T, DateTimeOffset})"/>
    public static IRuleBuilderOptions<T, long?> TimestampRequired<T>(this IRuleBuilder<T, long?> rule)
        => rule.Must(mills => mills is not null).WithMessage(Message);

    /// <summary>Adds the rule that a date can hold the time (<see cref="RepresentableInstant"/>); one left out passes.</summary>
    public static IRuleBuilderOptions<T, long?> Representable<T>(this IRuleBuilder<T, long?> rule)
        => rule.Must(mills => mills is null || RepresentableInstant.Holds(mills.Value)).WithMessage(RepresentableInstant.Message);

    /// <inheritdoc cref="Representable{T}(IRuleBuilder{T, long?})"/>
    public static IRuleBuilderOptions<T, long> Representable<T>(this IRuleBuilder<T, long> rule)
        => rule.Must(RepresentableInstant.Holds).WithMessage(RepresentableInstant.Message);

    /// <summary>A 400 whose detail is <see cref="Message"/>, for a check an action makes itself.</summary>
    public static ObjectResult TimestampRequiredProblem(this ControllerBase controller)
        => controller.BadRequestProblem(Message);
}
