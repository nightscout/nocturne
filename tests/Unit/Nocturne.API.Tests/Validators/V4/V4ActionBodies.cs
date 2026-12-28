using System.Reflection;
using Microsoft.AspNetCore.Mvc;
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
}
