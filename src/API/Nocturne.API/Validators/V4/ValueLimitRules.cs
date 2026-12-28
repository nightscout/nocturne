using System.Globalization;
using FluentValidation;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>The rule that a number of a V4 write is within its <see cref="ValueLimits"/>, and the one message that says so.</summary>
/// <remarks>
/// JSON has numbers larger than a <see cref="double"/> holds, such as <c>1e999</c>, which are read as
/// infinity; they are past every limit.
/// </remarks>
public static class ValueLimitRules
{
    /// <summary>Refuses a number past <paramref name="limit"/>, of either sign, or not a number.</summary>
    public static IRuleBuilderOptions<T, double> WithinLimit<T>(this IRuleBuilder<T, double> rule, double limit) =>
        rule.Must(value => ValueLimits.IsWithin(value, limit)).WithMessage(Message(limit));

    /// <summary>As <see cref="WithinLimit{T}(IRuleBuilder{T, double}, double)"/>; a value left out passes.</summary>
    public static IRuleBuilderOptions<T, double?> WithinLimit<T>(this IRuleBuilder<T, double?> rule, double limit) =>
        rule.Must(value => value is null || ValueLimits.IsWithin(value.Value, limit)).WithMessage(Message(limit));

    /// <inheritdoc cref="WithinLimit{T}(IRuleBuilder{T, double?}, double)"/>
    public static IRuleBuilderOptions<T, decimal?> WithinLimit<T>(this IRuleBuilder<T, decimal?> rule, double limit) =>
        rule.Must(value => value is null || ValueLimits.IsWithin((double)value.Value, limit)).WithMessage(Message(limit));

    /// <inheritdoc cref="WithinLimit{T}(IRuleBuilder{T, double}, double)"/>
    public static IRuleBuilderOptions<T, decimal> WithinLimit<T>(this IRuleBuilder<T, decimal> rule, double limit) =>
        rule.Must(value => ValueLimits.IsWithin((double)value, limit)).WithMessage(Message(limit));

    /// <inheritdoc cref="WithinLimit{T}(IRuleBuilder{T, double?}, double)"/>
    public static IRuleBuilderOptions<T, int?> WithinLimit<T>(this IRuleBuilder<T, int?> rule, double limit) =>
        rule.Must(value => value is null || ValueLimits.IsWithin(value.Value, limit)).WithMessage(Message(limit));

    /// <inheritdoc cref="WithinLimit{T}(IRuleBuilder{T, double}, double)"/>
    public static IRuleBuilderOptions<T, int> WithinLimit<T>(this IRuleBuilder<T, int> rule, double limit) =>
        rule.Must(value => ValueLimits.IsWithin(value, limit)).WithMessage(Message(limit));

    private static string Message(double limit) =>
        "{PropertyName} must be a number of at most " + limit.ToString("0", CultureInfo.InvariantCulture);
}
