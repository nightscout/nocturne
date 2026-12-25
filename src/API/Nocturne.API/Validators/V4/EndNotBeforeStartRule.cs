using System.Linq.Expressions;
using FluentValidation;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// The one rule that a V4 record does not end before it starts, and the one message that says so.
/// An end equal to the start passes, as does a record with no end or no start.
/// </summary>
public static class EndNotBeforeStartRule
{
    /// <summary>Adds the rule to the end of a period of days.</summary>
    public static IRuleBuilderOptions<T, DateOnly?> NotBefore<T>(
        this IRuleBuilder<T, DateOnly?> end, Expression<Func<T, DateOnly?>> start)
    {
        var startOf = start.Compile();
        return end.Must((record, value) => !(value < startOf(record))).WithMessage(MessageFor(start));
    }

    /// <summary>
    /// Adds the rule to the end of a period of time. The two are compared as instants, since a body may
    /// give each in its own offset.
    /// </summary>
    public static IRuleBuilderOptions<T, DateTime> NotBefore<T>(
        this IRuleBuilder<T, DateTime> end, Expression<Func<T, DateTime>> start)
    {
        var startOf = start.Compile();
        return end.Must((record, value) => value.AsUtc() >= startOf(record).AsUtc()).WithMessage(MessageFor(start));
    }

    private static string MessageFor(LambdaExpression start) =>
        $"{{PropertyPath}} must not be before {((MemberExpression)start.Body).Member.Name}";
}
