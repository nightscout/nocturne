using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nocturne.API.Services.Legacy;

/// <summary>
/// Rewrites every string a document holds, as Nightscout 15.0.9's <c>purifyObject</c> walks a body: the
/// document's own strings, those of its nested objects, dictionaries and lists, and those inside JSON values.
/// The members of each type are read once and kept, so a walk reflects nothing per document.
/// </summary>
internal static class StoredStrings
{
    private const int MaxDepth = 1024;

    private static readonly JsonSerializerOptions Output = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private enum Shape { Skip, Text, Json, Node, Dictionary, List, Object }

    private sealed record Member(string Name, string WireName, Shape Shape, bool Extension, Func<object, object?> Get, Action<object, object?>? Set);

    private sealed record Plan(Member[] Members);

    private static readonly ConcurrentDictionary<Type, Shape> Shapes = new();
    private static readonly ConcurrentDictionary<Type, Plan> Plans = new();

    /// <summary>Applies <paramref name="clean"/> to every string of <paramref name="document"/>.</summary>
    public static void Rewrite(object document, Func<string, string> clean) =>
        Walk(document, null, clean, 0);

    /// <summary>
    /// Applies <paramref name="clean"/> to the strings of the members of <paramref name="document"/> that
    /// <paramref name="named"/> names by wire name, including an extension key it names.
    /// </summary>
    public static void RewriteNamed(object document, IReadOnlyCollection<string> named, Func<string, string> clean) =>
        Walk(document, named, clean, 0);

    /// <summary>
    /// Removes the fields <paramref name="names"/> names from the extension data of <paramref name="document"/> itself, or from it when it is JSON,
    /// not of its nested objects, and returns those it had.
    /// </summary>
    /// <remarks>
    /// The document gets a dictionary of its own without them: a shallow copy shares the one it had, and a connector
    /// keeps a copy as it was read, to publish it a second time.
    /// </remarks>
    public static Dictionary<string, object> TakeUnknown(object document, IReadOnlyList<string> names)
    {
        var taken = new Dictionary<string, object>(StringComparer.Ordinal);
        if (document is JsonObject json)
        {
            foreach (var name in names)
            {
                if (json.Remove(name, out var value) && value is not null)
                    taken[name] = value;
            }
            return taken;
        }

        foreach (var member in PlanOf(document.GetType()).Members.Where(member => member.Extension))
        {
            if (member.Get(document) is not IDictionary fields || member.Set is not { } set || !names.Any(fields.Contains))
                continue;

            var rest = (IDictionary)Activator.CreateInstance(fields.GetType(), fields)!;
            foreach (var name in names.Where(fields.Contains))
            {
                taken[name] = fields[name]!;
                rest.Remove(name);
            }
            set(document, rest);
        }

        return taken;
    }

    /// <summary>Whether a member of <paramref name="type"/> is passed over by the walk.</summary>
    public static bool IsSkipped(Type type) => ShapeOf(type) == Shape.Skip;

    private static void Walk(object node, IReadOnlyCollection<string>? named, Func<string, string> clean, int depth)
    {
        if (node is JsonObject json)
        {
            WalkJson(json, clean, depth);
            return;
        }

        foreach (var member in PlanOf(node.GetType()).Members)
        {
            if (member.Extension)
            {
                WalkExtension(member.Get(node), named, clean, depth);
                continue;
            }

            if (named is not null && !named.Any(name => name == member.WireName || string.Equals(name, member.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            var value = member.Get(node);
            if (value is null)
                continue;

            var replacement = Visit(value, member.Shape, clean, depth + 1);
            if (!ReferenceEquals(replacement, value) && member.Set is { } set)
                set(node, replacement);
        }
    }

    /// <remarks>A changed member keeps its place: an ack repeats the document as it was sent.</remarks>
    private static void WalkJson(JsonObject json, Func<string, string> clean, int depth)
    {
        for (var i = 0; i < json.Count; i++)
        {
            if (json.GetAt(i).Value is not { } value)
                continue;
            var replacement = Visit(value, Shape.Node, clean, depth + 1);
            if (!ReferenceEquals(replacement, value))
                json.SetAt(i, (JsonNode?)replacement);
        }
    }

    private static void WalkExtension(object? extension, IReadOnlyCollection<string>? named, Func<string, string> clean, int depth)
    {
        if (extension is not IDictionary dictionary)
            return;

        foreach (var key in dictionary.Keys.OfType<string>().ToList())
        {
            if (named is not null && !named.Contains(key))
                continue;
            if (dictionary[key] is not { } value)
                continue;
            var replacement = Visit(value, ShapeOf(value.GetType()), clean, depth + 1);
            if (!ReferenceEquals(replacement, value))
                dictionary[key] = replacement;
        }
    }

    private static object? Visit(object value, Shape shape, Func<string, string> clean, int depth)
    {
        if (shape == Shape.Object && ShapeOf(value.GetType()) is var runtime and not Shape.Object)
            shape = runtime;
        if (depth > MaxDepth)
            throw new BadHttpRequestException("The document exceeds the sanitization complexity limit.", StatusCodes.Status400BadRequest);

        switch (shape)
        {
            case Shape.Skip:
                return value;
            case Shape.Text:
                var text = (string)value;
                var cleaned = clean(text);
                return string.Equals(cleaned, text, StringComparison.Ordinal) ? value : cleaned;
            case Shape.Json:
                var json = (JsonElement)value;
                return Changes(json, clean) ? Rewritten(json, clean) : value;
            case Shape.Node:
                var node = (JsonNode)value;
                var element = JsonSerializer.SerializeToElement(node);
                return Changes(element, clean) ? JsonNode.Parse(Rewritten(element, clean).GetRawText()) : value;
            case Shape.Dictionary:
                VisitDictionary((IDictionary)value, clean, depth);
                return value;
            case Shape.List:
                VisitList((IList)value, clean, depth);
                return value;
            default:
                Walk(value, null, clean, depth);
                return value;
        }
    }

    private static void VisitDictionary(IDictionary dictionary, Func<string, string> clean, int depth)
    {
        List<(object Key, object Value)>? changes = null;
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Value is not { } value)
                continue;
            var replacement = Visit(value, ShapeOf(value.GetType()), clean, depth + 1);
            if (!ReferenceEquals(replacement, value) && replacement is not null)
                (changes ??= []).Add((entry.Key, replacement));
        }

        foreach (var (key, replacement) in changes ?? [])
            dictionary[key] = replacement;
    }

    private static void VisitList(IList list, Func<string, string> clean, int depth)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not { } value)
                continue;
            var replacement = Visit(value, ShapeOf(value.GetType()), clean, depth + 1);
            if (!ReferenceEquals(replacement, value))
                list[i] = replacement;
        }
    }

    private static Plan PlanOf(Type type) => Plans.GetOrAdd(type, BuildPlan);

    private static Plan BuildPlan(Type type)
    {
        var members = new List<Member>();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
                continue;

            var extension = property.GetCustomAttribute<JsonExtensionDataAttribute>() is not null;
            var shape = ShapeOf(property.PropertyType);
            var canSet = property.SetMethod is { IsPublic: true };
            if (shape == Shape.Skip)
                continue;

            var wire = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
            members.Add(new Member(
                property.Name,
                wire,
                shape,
                extension,
                Getter(type, property),
                canSet ? Setter(type, property) : null));
        }

        return new Plan([.. members]);
    }

    private static Func<object, object?> Getter(Type type, PropertyInfo property)
    {
        var target = Expression.Parameter(typeof(object));
        var read = Expression.Convert(Expression.Property(Expression.Convert(target, type), property), typeof(object));
        return Expression.Lambda<Func<object, object?>>(read, target).Compile();
    }

    private static Action<object, object?> Setter(Type type, PropertyInfo property)
    {
        var target = Expression.Parameter(typeof(object));
        var value = Expression.Parameter(typeof(object));
        var assign = Expression.Assign(
            Expression.Property(Expression.Convert(target, type), property),
            Expression.Convert(value, property.PropertyType));
        return Expression.Lambda<Action<object, object?>>(assign, target, value).Compile();
    }

    private static Shape ShapeOf(Type type) => Shapes.GetOrAdd(type, ClassifyShape);

    private static Shape ClassifyShape(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string))
            return Shape.Text;
        if (underlying == typeof(JsonElement))
            return Shape.Json;
        if (typeof(JsonNode).IsAssignableFrom(underlying))
            return Shape.Node;
        if (underlying.IsValueType)
            return Shape.Skip;
        if (underlying == typeof(object))
            return Shape.Object;

        var contained = ContainedType(underlying, out var isDictionary);
        if (contained is not null)
            return ClassifyShape(contained) == Shape.Skip ? Shape.Skip : isDictionary ? Shape.Dictionary : Shape.List;

        return underlying.Namespace?.StartsWith("Nocturne.", StringComparison.Ordinal) == true ? Shape.Object : Shape.Skip;
    }

    private static Type? ContainedType(Type type, out bool isDictionary)
    {
        isDictionary = false;
        if (type.IsArray)
            return type.GetElementType();

        foreach (var contract in type.GetInterfaces().Prepend(type).Where(i => i.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();
            if (definition == typeof(IDictionary<,>))
            {
                isDictionary = true;
                return contract.GetGenericArguments()[1];
            }
        }

        foreach (var contract in type.GetInterfaces().Prepend(type).Where(i => i.IsGenericType))
        {
            if (contract.GetGenericTypeDefinition() == typeof(IList<>))
                return contract.GetGenericArguments()[0];
        }

        return null;
    }

    private static JsonElement Rewritten(JsonElement element, Func<string, string> clean) =>
        JsonSerializer.SerializeToElement(Rebuilt(element, clean), Output);

    private static bool Changes(JsonElement element, Func<string, string> clean)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return !string.Equals(clean(element.GetString()!), element.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (Changes(property.Value, clean))
                        return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (Changes(item, clean))
                        return true;
                }
                return false;
            default:
                return false;
        }
    }

    private static JsonNode? Rebuilt(JsonElement element, Func<string, string> clean)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                    obj[property.Name] = Rebuilt(property.Value, clean);
                return obj;
            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                    array.Add(Rebuilt(item, clean));
                return array;
            case JsonValueKind.String:
                return JsonValue.Create(clean(element.GetString()!));
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(element);
        }
    }
}
