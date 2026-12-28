using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Nocturne.API.Filters;

namespace Nocturne.API.Helpers;

/// <summary>
/// Reads a form body as Nightscout 15.0.9's <c>body-parser</c> does (its <c>extended</c> form, the <c>qs</c> package):
/// one object whose values are text, with <c>a[b]</c> for the field of an object, and <c>a[0]</c>, <c>a[]</c> or a
/// repeated name for the element of an array. An index past the larger of 100 and the number of fields is a name.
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

    /// <exception cref="InvalidDataException">
    /// The body holds too many fields, one too deep, or more names in brackets than a JSON body holds objects.
    /// </exception>
    internal static byte[] ToJson(string body)
    {
        var root = new Node();
        var count = 0;
        var names = 0;
        foreach (var field in new QueryStringEnumerable(body))
        {
            if (++count > MaxFields)
                throw new InvalidDataException($"A form holds at most {MaxFields} fields.");

            var node = root;
            var path = Path(field.DecodeName().ToString());
            if ((names += path.Count) > JsonBodySizeFilter.MaxLegacyObjects)
                throw new InvalidDataException("The fields of the form are nested too deep for their number.");
            foreach (var segment in path)
                node = node.Child(segment);
            node.Values.Add(field.DecodeValue().ToString());
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            root.WriteObject(writer, Math.Max(100, count));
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
            var segment = key[(open + 1)..close];
            var next = key.IndexOf('[', close);
            // qs reads each a[][b] as an array of its own and merges them, which puts them all in the first element.
            path.Add(segment.Length == 0 && next >= 0 && key.IndexOf(']', next) > 0 ? "0" : segment);
            if (path.Count > MaxDepth)
                throw new InvalidDataException($"A form field is at most {MaxDepth} levels deep.");
            open = next;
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

        public void WriteObject(Utf8JsonWriter writer, int lastIndex)
        {
            writer.WriteStartObject();
            foreach (var name in _names)
            {
                writer.WritePropertyName(name);
                _children[name].Write(writer, lastIndex);
            }

            writer.WriteEndObject();
        }

        private void Write(Utf8JsonWriter writer, int lastIndex)
        {
            if (_names.Count == 0 && Values.Count == 1)
            {
                writer.WriteStringValue(Values[0]);
                return;
            }

            if (_names.Count > 0 && Values.Count == 0 && !_names.All(name => IsIndex(name, lastIndex)))
            {
                WriteObject(writer, lastIndex);
                return;
            }

            writer.WriteStartArray();
            foreach (var value in Values)
                writer.WriteStringValue(value);
            if (_names.All(name => IsIndex(name, lastIndex)))
            {
                foreach (var name in _names.OrderBy(name => int.Parse(name, CultureInfo.InvariantCulture)))
                    _children[name].Write(writer, lastIndex);
            }
            else
            {
                WriteObject(writer, lastIndex);
            }

            writer.WriteEndArray();
        }

        private static bool IsIndex(string name, int lastIndex) =>
            int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index <= lastIndex
            && name == index.ToString(CultureInfo.InvariantCulture);
    }
}
