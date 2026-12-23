using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Namotion.Reflection;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;

namespace Nocturne.API.OpenApi;

/// <summary>
/// Marks required each property of a request body that the JSON reader refuses a body without: one with
/// <c>[JsonRequired]</c> or the <c>required</c> modifier. NSwag reads only <c>[Required]</c>, so the generated
/// clients would let either be left out.
/// </summary>
/// <remarks>
/// A type that only a response holds keeps what NSwag gave it: there the modifier binds our own code, and a client
/// may read an answer of a server that did not send the property yet. The runtime documents need none of this, since
/// their generator asks the JSON reader itself.
/// </remarks>
public sealed class RequiredBodyPropertyOperationProcessor : IOperationProcessor
{
    public bool Process(OperationProcessorContext context)
    {
        if (context is not AspNetCoreOperationProcessorContext { ApiDescription: { } description })
            return true;

        var seen = new HashSet<Type>();
        var pending = new Queue<Type>(description.ParameterDescriptions
            .Where(parameter => parameter.Source == BindingSource.Body)
            .Select(parameter => parameter.Type));

        while (pending.TryDequeue(out var type))
        {
            if (!seen.Add(type))
                continue;
            if (type.GetElementType() is { } element)
                pending.Enqueue(element);
            foreach (var argument in type.GetGenericArguments())
                pending.Enqueue(argument);
            if (!context.SchemaResolver.HasSchema(type, isIntegerEnumeration: false))
                continue;

            RequireProperties(context, type);
            if (type.BaseType is { } inherited)
                pending.Enqueue(inherited);
            foreach (var derived in type.GetCustomAttributes<JsonDerivedTypeAttribute>())
                pending.Enqueue(derived.DerivedType);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                pending.Enqueue(property.PropertyType);
        }

        return true;
    }

    private static void RequireProperties(OperationProcessorContext context, Type type)
    {
        var settings = context.Settings.SchemaSettings;
        var schema = context.SchemaResolver.GetSchema(type, isIntegerEnumeration: false);
        // A derived type's own properties are in the inline part of its allOf.
        var parts = schema.AllOf.Where(part => !part.HasReference).Prepend(schema).ToList();

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(ReaderRequires))
        {
            var name = settings.ReflectionService.GetPropertyName(property.ToContextualProperty(), settings);
            foreach (var part in parts)
                if (part.Properties.TryGetValue(name, out var described))
                    described.IsRequired = true;
        }
    }

    private static bool ReaderRequires(PropertyInfo property) =>
        property.IsDefined(typeof(JsonRequiredAttribute)) || property.IsDefined(typeof(RequiredMemberAttribute));
}
