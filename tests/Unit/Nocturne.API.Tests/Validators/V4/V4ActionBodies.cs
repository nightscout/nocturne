using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Tests.Controllers.V4.Base;
using Nocturne.API.Validators.V4;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>The types the V4 controller actions bind from the body, for the guards that check every one of them.</summary>
internal static class V4ActionBodies
{
    /// <summary>Each action with its body, or the item of its body when that is a root array.</summary>
    public static IEnumerable<(string Action, Type Body)> ActionBodies() =>
        typeof(CreateBolusRequestValidator).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t)
                        && t.Namespace?.StartsWith("Nocturne.API.Controllers.V4", StringComparison.Ordinal) == true)
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .SelectMany(m => m.GetParameters()
                    .Where(p => p.IsDefined(typeof(FromBodyAttribute), inherit: true))
                    .Select(p => (Action: $"{c.Name}.{m.Name}", Body: ElementTypeOf(p.ParameterType)))))
            .Where(a => IsCarriedType(a.Body))
            .Distinct();

    public static bool IsCarriedType(Type type) =>
        type is { IsClass: true } && type != typeof(string) && type.Namespace?.StartsWith("Nocturne", StringComparison.Ordinal) == true;

    /// <summary>The item type of a list, or the type itself when it is none.</summary>
    public static Type ElementTypeOf(Type body)
    {
        if (body.IsArray)
        {
            return body.GetElementType()!;
        }

        var enumerable = body != typeof(string)
            ? body.GetInterfaces().Append(body).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            : null;
        return enumerable?.GetGenericArguments()[0] ?? body;
    }

    /// <summary>The validator an action runs over <paramref name="body"/>, or null when none is registered.</summary>
    public static IValidator? RegisteredValidatorOf(Type body) =>
        (IValidator?)RegisteredValidators.Provider.GetService(typeof(IValidator<>).MakeGenericType(body));

    /// <summary>The properties that lead from <paramref name="body"/> to each one a client can send that is <paramref name="wanted"/>, at any depth.</summary>
    public static IEnumerable<PropertyInfo[]> PathsIn(Type body, Func<PropertyInfo, bool> wanted) => PathsIn(body, wanted, [], [body]);

    private static IEnumerable<PropertyInfo[]> PathsIn(Type type, Func<PropertyInfo, bool> wanted, PropertyInfo[] path, Type[] entered)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.SetMethod is { IsPublic: true }
                                 && p.GetIndexParameters().Length == 0
                                 && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always }))
        {
            PropertyInfo[] reached = [.. path, property];
            if (wanted(property))
            {
                yield return reached;
            }

            var child = ElementTypeOf(property.PropertyType);
            if (!IsCarriedType(child) || child.IsAbstract || entered.Contains(child))
            {
                continue;
            }

            foreach (var deeper in PathsIn(child, wanted, reached, [.. entered, child]))
            {
                yield return deeper;
            }
        }
    }

    /// <summary>
    /// A body whose property at the end of <paramref name="path"/> is <paramref name="value"/>, or a list that holds
    /// only that when the property is one, with one item in each list before it.
    /// </summary>
    public static object BodyWith(Type body, PropertyInfo[] path, object? value)
    {
        var root = NewOf(body);
        var current = root;
        foreach (var property in path)
        {
            var last = property == path[^1];
            var child = ElementTypeOf(property.PropertyType);
            if (!IsList(property))
            {
                var held = last ? value : property.GetValue(current) ?? NewOf(child);
                property.SetValue(current, held);
                current = held!;
                continue;
            }

            var items = Array.CreateInstance(child, 1);
            var item = last ? value : NewOf(child);
            items.SetValue(item, 0);
            property.SetValue(current, property.PropertyType.IsInstanceOfType(items) ? items : Activator.CreateInstance(property.PropertyType, items)!);
            current = item!;
        }

        return root;
    }

    /// <summary>The name a validator gives the property at the end of <paramref name="path"/>, in a body of <see cref="BodyWith"/>.</summary>
    public static string PlaceOf(PropertyInfo[] path) =>
        string.Join('.', path.Select(p => IsList(p) ? $"{p.Name}[0]" : p.Name));

    public static bool IsList(PropertyInfo property) => ElementTypeOf(property.PropertyType) != property.PropertyType;

    public static string KeyOf(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";

    private static object NewOf(Type type) =>
        type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type)!
            : RuntimeHelpers.GetUninitializedObject(type);
}
