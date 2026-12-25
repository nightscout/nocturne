using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using FluentAssertions;
using FluentValidation;
using Nocturne.API.Tests.Controllers.V4.Base;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Xunit;
using static Nocturne.API.Tests.Validators.V4.V4ActionBodies;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// Every list of objects a V4 body holds, at any depth, refuses a null item and names its place. A list that is
/// checked elsewhere is in <see cref="RefusedElsewhere"/> with its reason.
/// </summary>
/// <remarks>
/// It gives each list a null and runs the validator registered for the body, so it also sees a list no validator
/// names, which <see cref="NullItemRuleGuardTests"/> cannot. It does not see a list of strings, the values of a
/// dictionary, or a body bound as JSON. A null item of a root array is covered by
/// <see cref="Nocturne.API.Tests.Controllers.V4.Base.RootArrayBodyValidationTests"/>.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NullItemInBodyGuardTests
{
    private const string ClockFace = "ClockFaceConfig.Validate refuses it";

    private const string YearOverview = "YearOverviewColorPreferences.Validate refuses it";

    private static readonly Dictionary<string, string> RefusedElsewhere = new(StringComparer.Ordinal)
    {
        [Key<Food>(nameof(Food.Foods))] = "the V4 actions refuse it; the v1 food update binds the same type and stores it",
        [Key<CompressionLowBatchRequest>(nameof(CompressionLowBatchRequest.Items))] = "the action runs ValidateEachAsync over it",
        [Key<ClockFaceConfig>(nameof(ClockFaceConfig.Rows))] = ClockFace,
        [Key<ClockRow>(nameof(ClockRow.Elements))] = ClockFace,
        [Key<AlertRenotify>(nameof(AlertRenotify.Steps))] = "the alert engine refuses a step that is not an object",
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.AvgGlucoseBoundaries))] = YearOverview,
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.TirBoundaries))] = YearOverview,
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.BolusBoundaries))] = YearOverview,
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.BasalBoundaries))] = YearOverview,
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.TddBoundaries))] = YearOverview,
        [Key<YearOverviewColorPreferences>(nameof(YearOverviewColorPreferences.CarbsBoundaries))] = YearOverview,
        [Key<ServicesSettings>(nameof(ServicesSettings.AvailableServices))] = "never stored from a body: each read serves the catalog",
    };

    [Fact]
    public void Every_list_of_objects_in_a_body_refuses_a_null_item()
    {
        var offenders = ActionBodies()
            .SelectMany(a => Accepted(a.Body, RegisteredValidatorOf(a.Body)).Select(place => $"{a.Action}: {a.Body.Name}.{place}"))
            .Order(StringComparer.Ordinal);

        string.Join(Environment.NewLine, offenders).Should().BeEmpty(
            $"a null item reaches the action; add RuleForEach(...).NotNull() to the body's validator, or list it in {nameof(RefusedElsewhere)} with its reason");
    }

    [Fact]
    public void Every_listed_list_is_in_a_body()
    {
        var found = ActionBodies().Select(a => a.Body).Distinct().SelectMany(ListsIn).Select(path => KeyOf(path[^1])).ToHashSet();

        RefusedElsewhere.Keys.Except(found).Should().BeEmpty("an entry names a list a V4 body holds");
    }

    [Fact]
    public void The_scan_finds_a_list_with_no_rule_at_any_depth()
    {
        Accepted(typeof(Outer), validator: null).Should().BeEquivalentTo("Items[0]", "Items[0].Parts[0]", "Inner.Parts[0]");
    }

    [Fact]
    public void The_scan_passes_only_the_lists_that_have_a_rule()
    {
        var validator = new InlineValidator<Outer>();
        validator.RuleForEach(x => x.Items).NotNull();
        validator.RuleForEach(x => x.Inner!.Parts).NotNull().When(x => x.Inner is not null);

        Accepted(typeof(Outer), validator).Should().Equal("Items[0].Parts[0]");
    }

    private static IValidator? RegisteredValidatorOf(Type body) =>
        (IValidator?)RegisteredValidators.Provider.GetService(typeof(IValidator<>).MakeGenericType(body));

    /// <summary>The places of the null items <paramref name="validator"/> does not refuse in a <paramref name="body"/>.</summary>
    private static IEnumerable<string> Accepted(Type body, IValidator? validator)
    {
        foreach (var path in ListsIn(body).Where(path => !RefusedElsewhere.ContainsKey(KeyOf(path[^1]))))
        {
            var place = string.Join('.', path.Select(p => IsList(p) ? $"{p.Name}[0]" : p.Name));
            var refused = validator?.Validate(new ValidationContext<object>(WithANullIn(body, path)))
                .Errors.Any(failure => failure.PropertyName == place);
            if (refused != true)
            {
                yield return place;
            }
        }
    }

    /// <summary>The properties that lead from <paramref name="body"/> to each list of objects it can carry.</summary>
    private static IEnumerable<PropertyInfo[]> ListsIn(Type body) => ListsIn(body, [], [body]);

    private static IEnumerable<PropertyInfo[]> ListsIn(Type type, PropertyInfo[] path, Type[] entered)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.SetMethod is { IsPublic: true }
                                 && p.GetIndexParameters().Length == 0
                                 && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always }))
        {
            var child = ElementTypeOf(property.PropertyType);
            if (!IsCarriedType(child) || child.IsAbstract)
            {
                continue;
            }

            PropertyInfo[] reached = [.. path, property];
            if (IsList(property))
            {
                yield return reached;
            }

            if (entered.Contains(child))
            {
                continue;
            }

            foreach (var deeper in ListsIn(child, reached, [.. entered, child]))
            {
                yield return deeper;
            }
        }
    }

    /// <summary>A body whose list at the end of <paramref name="path"/> holds one null, with one item in each list before it.</summary>
    private static object WithANullIn(Type body, PropertyInfo[] path)
    {
        var root = NewOf(body);
        var current = root;
        foreach (var property in path)
        {
            var child = ElementTypeOf(property.PropertyType);
            if (!IsList(property))
            {
                var held = property.GetValue(current) ?? NewOf(child);
                property.SetValue(current, held);
                current = held;
                continue;
            }

            var items = Array.CreateInstance(child, 1);
            if (property == path[^1])
            {
                property.SetValue(current, ListOf(property.PropertyType, items));
                break;
            }

            var item = NewOf(child);
            items.SetValue(item, 0);
            property.SetValue(current, ListOf(property.PropertyType, items));
            current = item;
        }

        return root;
    }

    private static object ListOf(Type listType, Array items) =>
        listType.IsInstanceOfType(items) ? items : Activator.CreateInstance(listType, items)!;

    private static object NewOf(Type type) =>
        type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type)!
            : RuntimeHelpers.GetUninitializedObject(type);

    private static bool IsList(PropertyInfo property) => ElementTypeOf(property.PropertyType) != property.PropertyType;

    private static string KeyOf(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";

    private static string Key<T>(string property) => $"{typeof(T).Name}.{property}";

    private sealed class Outer
    {
        public List<Item>? Items { get; set; }
        public Holder? Inner { get; set; }
        public List<string>? Names { get; set; }

        [JsonIgnore]
        public List<Part>? Unbound { get; set; }

        public IReadOnlyList<Item> Derived => Items ?? [];
    }

    private sealed class Item
    {
        public Part[]? Parts { get; set; }
        public Outer? Parent { get; set; }
    }

    private sealed class Holder
    {
        public IReadOnlyList<Part>? Parts { get; init; }
    }

    private sealed class Part;
}
