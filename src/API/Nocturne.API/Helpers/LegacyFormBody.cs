using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Nocturne.API.Helpers;

/// <summary>
/// Reads a form body as Nightscout 15.0.9's <c>body-parser</c> does (its <c>extended</c> form, the <c>qs</c> package):
/// one object whose values are text, with <c>a[b]</c> for the field of an object, and <c>a[0]</c>, <c>a[]</c> or a
/// repeated name for the element of an array.
/// </summary>
internal static class LegacyFormBody
{
    private const int MaxFields = 50_000;
    private const int MaxDepth = 32;

    /// <summary>Whether <paramref name="body"/> is an object or an array of objects as JSON.</summary>
    internal static bool IsJson(string body)
    {
        var text = body.AsSpan().TrimStart();
        return text.StartsWith("{") || (text.StartsWith("[") && text[1..].TrimStart().StartsWith("{"));
    }

    /// <exception cref="InvalidDataException">The body holds too many fields, or one too long or too deep.</exception>
    internal static byte[] ToJson(string body)
    {
        var root = new Node();
        using var fields = new FormReader(body);
        for (var count = 1; fields.ReadNextPair() is { } field; count++)
        {
            if (count > MaxFields)
                throw new InvalidDataException($"A form holds at most {MaxFields} fields.");

            var node = root;
            foreach (var segment in Path(field.Key))
                node = node.Child(segment);
            node.Values.Add(field.Value);
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            root.WriteObject(writer);
        return stream.ToArray();
    }

    private static List<string> Path(string key)
    {
        var open = key.IndexOf('[');
        if (open < 0 || key.IndexOf(']', open) < 0)
            return [key];

        List<string> path = open == 0 ? [] : [key[..open]];
        while (open >= 0 && key.IndexOf(']', open) is > 0 and var close)
        {
            path.Add(key[(open + 1)..close]);
            if (path.Count > MaxDepth)
                throw new InvalidDataException($"A form field is at most {MaxDepth} levels deep.");
            open = key.IndexOf('[', close);
        }

        return path;
    }

    private sealed class Node
    {
        private readonly Dictionary<string, Node> _children = new(StringComparer.Ordinal);
        private readonly List<string> _names = [];
        private int _appended;

        public List<string> Values { get; } = [];

        /// <summary>The child <paramref name="segment"/> names; an empty one names a new element each time.</summary>
        public Node Child(string segment)
        {
            if (segment.Length == 0)
            {
                do
                    segment = (_appended++).ToString(CultureInfo.InvariantCulture);
                while (_children.ContainsKey(segment));
            }

            if (_children.TryGetValue(segment, out var child))
                return child;

            _names.Add(segment);
            return _children[segment] = new Node();
        }

        public void WriteObject(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            foreach (var name in _names)
            {
                writer.WritePropertyName(name);
                _children[name].Write(writer);
            }

            writer.WriteEndObject();
        }

        private void Write(Utf8JsonWriter writer)
        {
            if (_names.Count == 0 && Values.Count == 1)
            {
                writer.WriteStringValue(Values[0]);
                return;
            }

            if (_names.Count > 0 && Values.Count == 0 && !_names.All(IsIndex))
            {
                WriteObject(writer);
                return;
            }

            writer.WriteStartArray();
            foreach (var value in Values)
                writer.WriteStringValue(value);
            if (_names.All(IsIndex))
            {
                foreach (var name in _names.OrderBy(name => int.Parse(name, CultureInfo.InvariantCulture)))
                    _children[name].Write(writer);
            }
            else
            {
                WriteObject(writer);
            }

            writer.WriteEndArray();
        }

        private static bool IsIndex(string name) =>
            int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index < MaxFields
            && name == index.ToString(CultureInfo.InvariantCulture);
    }
}
