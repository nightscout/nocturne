using System.Reflection;
using FluentAssertions;
using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.API.Tests.Validators.V4.V4ActionBodies;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// Every fractional number a V4 body holds, at any depth, refuses one past <see cref="ValueLimits"/> and names its
/// place. A number that is never stored, or is checked elsewhere, is in <see cref="CheckedElsewhere"/> with its reason.
/// </summary>
/// <remarks>It does not see the values of a dictionary, a body bound as JSON, a date, or a whole number other than an offset
/// from UTC.</remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NumberInBodyGuardTests
{
    private static readonly Dictionary<string, string> CheckedElsewhere = new(StringComparer.Ordinal)
    {
        [$"{nameof(CreateTrackerDefinitionRequest)}.{nameof(CreateTrackerDefinitionRequest.LowReservoirUnits)}"] = "TrackerDefinition checks it",
        [$"{nameof(UpdateTrackerDefinitionRequest)}.{nameof(UpdateTrackerDefinitionRequest.LowReservoirUnits)}"] = "TrackerDefinition checks it",
        [$"{nameof(Food)}.{nameof(Food.UtcOffset)}"] = "kept as sent and served back; nothing calculates with it",
    };

    /// <summary>
    /// Settings a screen or a looping app keeps for itself, which are served back to it. The one the server calculates
    /// with, Loop's maximum basal rate, is read through <see cref="ValueLimits"/>.
    /// </summary>
    private static readonly HashSet<Type> Settings =
    [
        typeof(AlarmProfileConfiguration), typeof(ClockFaceConfig), typeof(LoopProfileSettings), typeof(RemoteControlRegistration),
        typeof(UISettingsConfiguration), typeof(UserDisplayPreferences),
    ];

    /// <summary>The bodies of the statistics controller are what it calculates from, and nothing stores them.</summary>
    private static IEnumerable<(string Action, Type Body)> StoredBodies() =>
        ActionBodies().Where(a => !a.Action.StartsWith(nameof(StatisticsController), StringComparison.Ordinal));

    [Fact]
    public void Every_number_in_a_body_has_a_limit()
    {
        var offenders = StoredBodies()
            .SelectMany(a => Accepted(a.Body, RegisteredValidatorOf(a.Body)).Select(place => $"{a.Action}: {place}"))
            .Order(StringComparer.Ordinal);

        string.Join(Environment.NewLine, offenders).Should().BeEmpty(
            $"a number no reader can use reaches the action; add {nameof(ValueLimitRules.WithinLimit)} to the body's validator, or list it in {nameof(CheckedElsewhere)} with its reason");
    }

    [Fact]
    public void Every_listed_number_is_in_a_body()
    {
        var found = StoredBodies().Select(a => a.Body).Distinct().SelectMany(NumbersIn).Select(path => KeyOf(path[^1])).ToHashSet();

        CheckedElsewhere.Keys.Except(found).Should().BeEmpty("an entry names a number a V4 body holds");
    }

    [Fact]
    public void The_scan_finds_a_number_that_misses_one_end()
    {
        var validator = new InlineValidator<Outer>();
        validator.RuleFor(x => x.Dose).GreaterThanOrEqualTo(0);
        validator.RuleFor(x => x.Weight).WithinLimit(10);
        validator.RuleForEach(x => x.Curve).Must(value => double.IsFinite(value));

        Accepted(typeof(Outer), validator).Should().BeEquivalentTo("Outer.Dose", "Outer.Curve[0]", "Outer.Items[0].Dose");
    }

    /// <summary>The places in <paramref name="body"/> where <paramref name="validator"/> takes a number of any size.</summary>
    private static IEnumerable<string> Accepted(Type body, IValidator? validator) =>
        NumbersIn(body)
            .Where(path => !CheckedElsewhere.ContainsKey(KeyOf(path[^1])))
            .Where(path => !ExtremesOf(path[^1]).All(value =>
                validator?.Validate(new ValidationContext<object>(BodyWith(body, path, value)))
                    .Errors.Any(failure => Names(failure.PropertyName, PlaceOf(path))) == true))
            .Select(path => $"{body.Name}.{PlaceOf(path)}");

    /// <summary>Whether a failure is of the number at <paramref name="place"/>, or of the item that holds it.</summary>
    private static bool Names(string failed, string place) =>
        failed == place || place.StartsWith(failed + ".", StringComparison.Ordinal);

    private static IEnumerable<PropertyInfo[]> NumbersIn(Type body) => 
        PathsIn(body, p => NumberTypeOf(p) is not null)
            .Where(path => !path.Select(p => ElementTypeOf(p.PropertyType)).Prepend(body).Any(Settings.Contains));

    private static object[] ExtremesOf(PropertyInfo property) =>
        NumberTypeOf(property) switch
        {
            { } type when type == typeof(decimal) => [decimal.MaxValue, decimal.MinValue],
            { } type when type == typeof(int) => [int.MaxValue, int.MinValue],
            { } type when type == typeof(long) => [long.MaxValue, long.MinValue],
            _ => [1e300, -1e300, double.PositiveInfinity],
        };

    private static Type? NumberTypeOf(PropertyInfo property)
    {
        var type = ElementTypeOf(property.PropertyType);
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(double) || type == typeof(decimal) || property.Name == "UtcOffset" ? type : null;
    }

    private sealed class Outer
    {
        public double Dose { get; set; }
        public decimal? Weight { get; set; }
        public List<double>? Curve { get; set; }
        public List<Item>? Items { get; set; }
    }

    private sealed class Item
    {
        public double? Dose { get; set; }
    }
}
