using System.Collections;
using System.Reflection;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests;

/// <summary>
/// Every Guid an imported record carries came from the remote instance, so one the import keeps is
/// written into the local database as the remote's id. These tests fill every Guid of each imported
/// type, its nested records included, and fail on one that is neither cleared nor in
/// <see cref="Kept"/>.
/// </summary>
/// <remarks>
/// <see cref="IV4Record.Id"/> is not listed: the import clears it, and the publish stamps a local one.
/// </remarks>
public class ImportedIdGuardTests
{
    /// <summary>The ids an imported record keeps, each with why the remote's value is right locally.</summary>
    private static readonly IReadOnlyDictionary<string, string> Kept = new Dictionary<string, string>
    {
        [nameof(IV4Record.CorrelationId)] =
            "names no row: the records split from one treatment share it, and each arrives with the same value",
    };

    /// <summary>The types the crawl passes through <see cref="ImportHelper.PrepareForImport{T}"/>.</summary>
    public static TheoryData<Type> PreparedTypes =>
    [
        typeof(SensorGlucose), typeof(BGCheck), typeof(Bolus), typeof(CarbIntake),
        typeof(BolusCalculation), typeof(Note), typeof(DeviceEvent), typeof(TempBasal), typeof(BasalInjection),
    ];

    /// <summary>
    /// The types the connector publishes as the remote sent them. Each must carry no Guid, since
    /// nothing clears one.
    /// </summary>
    public static TheoryData<Type> UnpreparedTypes =>
    [
        typeof(StateSpan), typeof(Activity), typeof(Profile), typeof(Food), typeof(DeviceStatus),
    ];

    [Theory]
    [MemberData(nameof(PreparedTypes))]
    public void APreparedRecordKeepsOnlyTheListedIds(Type type)
    {
        var record = (IV4Record)Activator.CreateInstance(type)!;
        Fill(record);

        IdsOf(record, "").Should().BeEquivalentTo(IdPaths(type, "", []),
            "the fill must reach every Guid the type declares, or the check below proves nothing");

        var prepared = Prepare(type, record);

        IdsOf(prepared, "").Should().BeEquivalentTo(Kept.Keys,
            "each other id names a row of the remote instance");
    }

    /// <summary>
    /// One rule clears the insulin id of every record that holds an insulin context, so a type that
    /// gains one is covered without a case of its own. Their other ids are cleared per type, which the
    /// guard above holds for the types the connector imports.
    /// </summary>
    [Fact]
    public void EveryRecordThatHoldsAnInsulinContextHasItsPatientInsulinIdCleared()
    {
        var holders = typeof(IV4Record).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IV4Record).IsAssignableFrom(t)
                && typeof(IInsulinContextHolder).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            .ToList();
        holders.Should().Contain([typeof(Bolus), typeof(BasalInjection), typeof(TempBasal)]);

        foreach (var type in holders)
        {
            var record = (IV4Record)Activator.CreateInstance(type)!;
            ((IInsulinContextHolder)record).InsulinContext = new TreatmentInsulinContext { PatientInsulinId = Guid.CreateVersion7() };

            var prepared = (IInsulinContextHolder)Prepare(type, record);

            prepared.InsulinContext!.PatientInsulinId.Should().BeEmpty("{0} names no insulin of this instance", type.Name);
        }
    }

    /// <summary>A record that adds an insulin context must implement the interface the rule above reads.</summary>
    [Fact]
    public void EveryRecordWithAnInsulinContextPropertyIsAnInsulinContextHolder() =>
        typeof(IV4Record).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IV4Record).IsAssignableFrom(t)
                && t.GetProperties().Any(p => p.PropertyType == typeof(TreatmentInsulinContext))
                && !typeof(IInsulinContextHolder).IsAssignableFrom(t))
            .Should().BeEmpty();

    [Theory]
    [MemberData(nameof(UnpreparedTypes))]
    public void AnUnpreparedRecordCarriesNoId(Type type) =>
        IdPaths(type, "", []).Should().BeEmpty();

    /// <summary>The walk reaches a Guid nested in a record, so the guard covers one.</summary>
    [Fact]
    public void TheWalkReachesANestedId() =>
        IdPaths(typeof(Bolus), "", []).Should().Contain(
            $"{nameof(Bolus.InsulinContext)}.{nameof(TreatmentInsulinContext.PatientInsulinId)}");

    private static object Prepare(Type type, IV4Record record)
    {
        var array = Array.CreateInstance(type, 1);
        array.SetValue(record, 0);
        var prepared = (IEnumerable)typeof(ImportHelper)
            .GetMethod(nameof(ImportHelper.PrepareForImport))!
            .MakeGenericMethod(type)
            .Invoke(null, [array, PatientLinks.None])!;
        return prepared.Cast<object>().Single();
    }

    private static bool IsModel(Type type) =>
        type.IsClass && type != typeof(string) && type.Assembly == typeof(IV4Record).Assembly;

    private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    /// <summary>The model type a collection holds, or null for a type that is not one.</summary>
    private static Type? ElementOf(Type type) =>
        type == typeof(string)
            ? null
            : type.IsArray
                ? type.GetElementType()
                : type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type)
                    ? type.GetGenericArguments().LastOrDefault(IsModel)
                    : null;

    /// <summary>Those an answer of the remote instance can set: one ignored by the serializer is never in it.</summary>
    private static IEnumerable<PropertyInfo> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
                && p.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition != JsonIgnoreCondition.Always);

    /// <summary>The path of every Guid property the type declares, through nested records.</summary>
    private static List<string> IdPaths(Type type, string prefix, HashSet<Type> visiting)
    {
        var paths = new List<string>();
        if (!visiting.Add(type))
            return paths;

        foreach (var property in Properties(type))
        {
            var propertyType = Underlying(property.PropertyType);
            var path = prefix + property.Name;
            if (propertyType == typeof(Guid))
                paths.Add(path);
            else if (ElementOf(propertyType) is { } element)
                paths.AddRange(IdPaths(element, path + "[].", visiting));
            else if (IsModel(propertyType))
                paths.AddRange(IdPaths(propertyType, path + ".", visiting));
        }

        visiting.Remove(type);
        return paths;
    }

    /// <summary>Sets every Guid to a fresh value, creating each nested record and one element of each collection.</summary>
    private static void Fill(object target)
    {
        foreach (var property in Properties(target.GetType()))
        {
            var propertyType = Underlying(property.PropertyType);
            if (propertyType == typeof(Guid))
                property.SetValue(target, Guid.CreateVersion7());
            else if (ElementOf(propertyType) is { } element)
                property.SetValue(target, OneOf(propertyType, element));
            else if (IsModel(propertyType) && Filled(propertyType) is { } child)
                property.SetValue(target, child);
        }
    }

    private static object? Filled(Type type)
    {
        if (type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null)
            return null;
        var instance = Activator.CreateInstance(type)!;
        Fill(instance);
        return instance;
    }

    private static object? OneOf(Type collection, Type element)
    {
        if (Filled(element) is not { } item)
            return null;
        var array = Array.CreateInstance(element, 1);
        array.SetValue(item, 0);
        if (collection.IsAssignableFrom(array.GetType()))
            return array;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
        list.Add(item);
        return collection.IsAssignableFrom(list.GetType()) ? list : null;
    }

    /// <summary>The path of every Guid property that holds a value other than empty.</summary>
    private static List<string> IdsOf(object? target, string prefix)
    {
        var paths = new List<string>();
        if (target is null)
            return paths;

        foreach (var property in Properties(target.GetType()))
        {
            var value = property.GetValue(target);
            var path = prefix + property.Name;
            switch (value)
            {
                case Guid id:
                    if (id != Guid.Empty)
                        paths.Add(path);
                    break;
                case string:
                    break;
                case IEnumerable items when ElementOf(Underlying(property.PropertyType)) is not null:
                    foreach (var item in items)
                        paths.AddRange(IdsOf(item, path + "[]."));
                    break;
                case not null when IsModel(value.GetType()):
                    paths.AddRange(IdsOf(value, path + "."));
                    break;
            }
        }

        return paths;
    }
}
