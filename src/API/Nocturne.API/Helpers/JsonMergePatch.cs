using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// JSON merge-patch. <see cref="ApplyInPlace{T}"/> changes the top-level properties a patch names on a
/// record: each replaces the record's value whole, nested objects are not merged, and no other property
/// changes. <see cref="Merge"/> is RFC 7386.
/// </summary>
internal static class JsonMergePatch
{
    /// <summary>
    /// RFC 7386: a property the patch names replaces the target's, a <c>null</c> deletes it, a
    /// property it leaves out is kept, and a nested object merges recursively. Anything other
    /// than an object replaces the target whole.
    /// </summary>
    /// <param name="target">Edited in place when it is an object.</param>
    /// <param name="patch">The patch to merge over <paramref name="target"/>.</param>
    /// <returns>The merged document.</returns>
    public static JsonNode? Merge(JsonNode? target, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            return JsonNode.Parse(patch.GetRawText());

        var result = target as JsonObject ?? new JsonObject();
        foreach (var prop in patch.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Null)
                result.Remove(prop.Name);
            else if (prop.Value.ValueKind == JsonValueKind.Object && result[prop.Name] is JsonObject child)
                Merge(child, prop.Value);
            else
                result[prop.Name] = Merge(null, prop.Value);
        }

        return result;
    }

    /// <summary>
    /// Refuses a patch that names, at any depth, a key that is not the JSON name of a property of
    /// the type it lands on. The merge and the typed read both match names exactly, so a key that
    /// differs only in case would merge as a second property and then be dropped on the read.
    /// Objects typed as a dictionary take any key, and a value typed as <see cref="object"/> or a
    /// JSON node is not checked.
    /// </summary>
    /// <param name="type">The type <paramref name="patch"/> is read as.</param>
    /// <param name="patch">The patch to check.</param>
    /// <param name="options">The options the merged document is read with.</param>
    /// <exception cref="InputRefusedException">A key in the patch is not a property name.</exception>
    public static void EnsureNamesOf(Type type, JsonElement patch, JsonSerializerOptions options)
    {
        options.MakeReadOnly(populateMissingResolver: true);
        EnsureNamesOf(type, patch, options, "");
    }

    private static void EnsureNamesOf(Type type, JsonElement patch, JsonSerializerOptions options, string path)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        switch (patch.ValueKind)
        {
            case JsonValueKind.Array:
                if (ElementTypeOf(type, dictionary: false) is { } item)
                {
                    var index = 0;
                    foreach (var element in patch.EnumerateArray())
                        EnsureNamesOf(item, element, options, $"{path}[{index++}]");
                }
                break;

            case JsonValueKind.Object:
                var info = options.GetTypeInfo(type);
                if (info.Kind == JsonTypeInfoKind.Dictionary)
                {
                    if (ElementTypeOf(type, dictionary: true) is { } value)
                    {
                        foreach (var prop in patch.EnumerateObject())
                            EnsureNamesOf(value, prop.Value, options, Join(path, prop.Name));
                    }
                }
                else if (info.Kind == JsonTypeInfoKind.Object)
                {
                    foreach (var prop in patch.EnumerateObject())
                    {
                        var at = Join(path, prop.Name);
                        var known = info.Properties.FirstOrDefault(p => p.Name == prop.Name)
                            ?? throw new InputRefusedException($"{LogText.Quote(at)} is not a property of {type.Name}.");
                        EnsureNamesOf(known.PropertyType, prop.Value, options, at);
                    }
                }
                break;
        }
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private static Type? ElementTypeOf(Type type, bool dictionary)
    {
        if (type.IsArray)
            return type.GetElementType();

        foreach (var candidate in type.GetInterfaces().Prepend(type))
        {
            if (!candidate.IsGenericType)
                continue;

            var definition = candidate.GetGenericTypeDefinition();
            if (dictionary
                    ? definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)
                    : definition == typeof(IEnumerable<>))
                return candidate.GetGenericArguments()[^1];
        }

        return null;
    }

    /// <summary>
    /// Changes <paramref name="target"/> by the fields <paramref name="patch"/> names and removes the
    /// ones <paramref name="unset"/> names, and nothing else: every other property keeps the value the
    /// record holds, including one the wire form does not carry and one it derives. The serializer reads
    /// each named field into the record as it reads a document, so a field whose setter sets more than
    /// one property keeps that meaning, and a name the record's type does not know lands in its
    /// extension data. A removed field reads as a record without it does: the value a new instance
    /// holds. <paramref name="adjust"/> runs on the changed record with the patch, for a rule that ties
    /// one property to another.
    /// </summary>
    /// <param name="target">The record to change.</param>
    /// <param name="patch">The fields to set, by wire name.</param>
    /// <param name="adjust">Runs after the change.</param>
    /// <param name="unset">The wire names to remove.</param>
    /// <param name="options">What the patch is read with; the serializer defaults when null.</param>
    /// <remarks>
    /// The record is changed field by field, so a value the serializer cannot read leaves the fields
    /// before it changed.
    /// For a merge whose failure is the server's own, or whose caller handles a
    /// <see cref="JsonException"/> itself. A patch a client sent to an endpoint goes through
    /// <see cref="ApplyClientPatch{T}"/>, so the v3 filter can answer it with a 400.
    /// </remarks>
    /// <exception cref="JsonException">
    /// The patch is not an object, or a named field's value cannot be read as its property's type.
    /// </exception>
    public static void ApplyInPlace<T>(
        T target,
        JsonElement patch,
        Action<T, JsonElement>? adjust = null,
        IEnumerable<string>? unset = null,
        JsonSerializerOptions? options = null)
        where T : class =>
        Apply(target, patch, adjust, unset, options, fromClient: false);

    /// <summary>The wire names of the fields <paramref name="patch"/> sets or removes; none when it is not an object.</summary>
    public static string[] NamesOf(JsonElement patch) =>
        patch.ValueKind == JsonValueKind.Object ? [.. patch.EnumerateObject().Select(field => field.Name)] : [];

    /// <summary>
    /// <see cref="ApplyInPlace{T}"/> for a patch a client sent.
    /// </summary>
    /// <exception cref="UnreadablePatchException">
    /// The patch is not an object, or a named field's value cannot be read as its property's type.
    /// </exception>
    public static void ApplyClientPatch<T>(
        T target,
        JsonElement patch,
        Action<T, JsonElement>? adjust = null,
        IEnumerable<string>? unset = null,
        JsonSerializerOptions? options = null)
        where T : class =>
        Apply(target, patch, adjust, unset, options, fromClient: true);

    private static void Apply<T>(
        T target,
        JsonElement patch,
        Action<T, JsonElement>? adjust,
        IEnumerable<string>? unset,
        JsonSerializerOptions? options,
        bool fromClient)
        where T : class
    {
        if (patch.ValueKind != JsonValueKind.Object)
            throw fromClient ? new UnreadablePatchException("The patch is not an object.") : new JsonException("The patch is not an object.");

        var plan = NamedFields<T>.PlanFor(options ?? JsonSerializerOptions.Default);
        plan.Set(target, patch, fromClient);
        foreach (var name in unset ?? [])
            plan.Clear(target, name);
        adjust?.Invoke(target, patch);
    }

    /// <summary>
    /// The wire name <paramref name="options"/> reads <paramref name="key"/> as for <typeparamref name="T"/>:
    /// the property's own name when the options match names without regard to case. A key the type does
    /// not know stays as sent. The extension data property is not a field.
    /// </summary>
    public static string WireName<T>(string key, JsonSerializerOptions options)
        where T : class
    {
        var comparison = options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return options.GetTypeInfo(typeof(T)).Properties
            .FirstOrDefault(property => !property.IsExtensionData && string.Equals(property.Name, key, comparison))?.Name ?? key;
    }

    private static class NamedFields<T> where T : class
    {
        [ThreadStatic]
        private static T? _target;

        private static readonly ConditionalWeakTable<JsonSerializerOptions, Plan> Plans = new();

        private static readonly PropertyInfo? ExtensionData = typeof(T).GetProperties()
            .FirstOrDefault(property => property.IsDefined(typeof(JsonExtensionDataAttribute)));

        public static Plan PlanFor(JsonSerializerOptions source) => Plans.GetValue(source, Build);

        private static Plan Build(JsonSerializerOptions source) => new(new JsonSerializerOptions(source)
        {
            TypeInfoResolver = (source.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(info =>
            {
                if (info.Type == typeof(T))
                    info.CreateObject = Take;
            }),
        });

        private static T Take()
        {
            var target = _target;
            _target = null;
            return target ?? Activator.CreateInstance<T>();
        }

        public sealed class Plan(JsonSerializerOptions options)
        {
            private readonly ConcurrentDictionary<string, Clearing> _clearings = new();

            public void Set(T target, JsonElement patch, bool fromClient)
            {
                _target = target;
                try
                {
                    JsonSerializer.Deserialize<T>(patch.GetRawText(), options);
                }
                catch (JsonException ex) when (fromClient)
                {
                    throw new UnreadablePatchException(ex.Message, ex);
                }
                finally
                {
                    _target = null;
                }
            }

            public void Clear(T target, string name)
            {
                var property = options.GetTypeInfo(typeof(T)).Properties.FirstOrDefault(p => !p.IsExtensionData && p.Name == name);
                if (property is null)
                {
                    if (ExtensionData?.GetValue(target) is System.Collections.IDictionary extra)
                        extra.Remove(name);
                }
                else if (property.Set is { } set)
                {
                    var clearing = _clearings.GetOrAdd(name, _ => Clearing.Of(property));
                    var fresh = Activator.CreateInstance<T>();
                    set(target, clearing.Null ? null : property.Get?.Invoke(fresh));
                    foreach (var settled in clearing.Settled)
                        settled.SetValue(target, settled.GetValue(fresh));
                }
            }

            private sealed record Clearing(bool Null, IReadOnlyList<PropertyInfo> Settled)
            {
                private static readonly PropertyInfo[] Plain = typeof(T)
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
                        && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
                    .ToArray();

                /// <summary>
                /// How a removed field reads as a record without it: null when a null setter leaves a new
                /// instance as it was, else the value a new instance holds; and the plain properties that
                /// setting it moves, which go back to what a new instance holds.
                /// </summary>
                public static Clearing Of(JsonPropertyInfo property)
                {
                    var type = property.PropertyType;
                    var nullable = !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;
                    var untouched = Activator.CreateInstance<T>();
                    var held = property.Get?.Invoke(untouched);
                    var cleared = Activator.CreateInstance<T>();
                    var useNull = false;
                    if (nullable)
                    {
                        property.Set!(cleared, null);
                        useNull = Equals(held, property.Get?.Invoke(cleared));
                    }

                    cleared = Activator.CreateInstance<T>();
                    property.Set!(cleared, useNull ? null : held);

                    var own = (property.AttributeProvider as PropertyInfo)?.Name;
                    var settled = Plain
                        .Where(p => p.Name != own && !Equals(p.GetValue(untouched), p.GetValue(cleared)))
                        .ToList();
                    return new Clearing(useNull, settled);
                }
            }
        }
    }
}
