using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nocturne.Connectors.Core.Services.ResponseCapture;

/// <summary>
/// The one place a captured response is redacted before it is kept: credentials by name, the account's
/// identity by value.
/// </summary>
/// <remarks>
/// A field is secret when its name, lowered and with <c>-</c>, <c>_</c> and <c>.</c> removed, is in
/// <see cref="SecretNames"/> or contains one of <see cref="SecretFragments"/>. Its whole value is
/// replaced, in JSON at any depth, in form fields, in XML elements and in the URL's query. The account's
/// own values (<see cref="ConnectorCall.AccountValues"/>) are replaced wherever they appear, since an
/// upstream echoes them under names no list can anticipate. Every other value, clinical readings and
/// timestamps among them, is kept as the upstream sent it: answering questions about those is what a
/// capture is for. Response headers are not kept at all.
/// </remarks>
public static partial class CaptureRedaction
{
    public const string Mask = "[redacted]";

    /// <summary>Names that are secret as a whole word.</summary>
    private static readonly HashSet<string> SecretNames = new(StringComparer.Ordinal)
    {
        "email",
        "emailaddress",
        "mail",
        "username",
        "login",
        "loginname",
        "patientusername",
    };

    /// <summary>Fragments that make any name containing them secret.</summary>
    private static readonly string[] SecretFragments =
    [
        "authorization",
        "authtoken",
        "bearer",
        "cookie",
        "credential",
        "token",
        "password",
        "passwd",
        "secret",
        "apikey",
        "sessionid",
        "signature",
    ];

    private static readonly JsonSerializerOptions Output = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Shorter account values are not replaced by value: they would match inside unrelated text.</summary>
    private const int MinimumAccountValueLength = 3;

    /// <summary>True when a field named <paramref name="name"/> holds a secret.</summary>
    public static bool IsSecretName(string name)
    {
        var normalized = Normalize(name);
        return SecretNames.Contains(normalized)
            || SecretFragments.Any(fragment => normalized.Contains(fragment, StringComparison.Ordinal));
    }

    /// <summary>
    /// <paramref name="uri"/> without user information, with every secret query value masked and every
    /// account value replaced.
    /// </summary>
    public static string RedactUrl(Uri uri, IReadOnlyList<string> accountValues)
    {
        if (!uri.IsAbsoluteUri)
            return ReplaceAccountValues(uri.OriginalString, accountValues, escaped: true);

        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
        if (builder.Query.Length > 1)
            builder.Query = RedactForm(builder.Query[1..], accountValues);

        return ReplaceAccountValues(builder.Uri.AbsoluteUri, accountValues, escaped: true);
    }

    /// <summary>
    /// The body as text, redacted by its media type: JSON and form bodies field by field, anything else
    /// by XML element and by value.
    /// </summary>
    public static string RedactBody(string body, string? mediaType, IReadOnlyList<string> accountValues)
    {
        if (body.Length == 0)
            return body;

        if (mediaType is not null && mediaType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return RedactForm(body, accountValues);

        if (LooksLikeJson(body, mediaType) && TryRedactJson(body, accountValues) is { } json)
            return json;

        return ReplaceAccountValues(RedactXmlElements(body), accountValues, escaped: false);
    }

    private static bool LooksLikeJson(string body, string? mediaType)
    {
        if (mediaType is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            return true;

        var first = body.AsSpan().TrimStart();
        return first.Length > 0 && first[0] is '{' or '[' or '"';
    }

    private static string? TryRedactJson(string body, IReadOnlyList<string> accountValues)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is null)
            return body;

        // A body that is one bare string is a session id or a token (Dexcom Share signs in that way),
        // never a reading.
        if (root is JsonValue bare && bare.TryGetValue<string>(out _))
            return JsonValue.Create(Mask)!.ToJsonString(Output);

        root = RedactNode(root, accountValues);
        return root.ToJsonString(Output);
    }

    private static JsonNode RedactNode(JsonNode node, IReadOnlyList<string> accountValues)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (IsSecretName(name))
                        obj[name] = Mask;
                    else if (obj[name] is { } child && RedactNode(child, accountValues) is var redacted
                        && !ReferenceEquals(redacted, child))
                        obj[name] = redacted;
                }

                return obj;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is { } item && RedactNode(item, accountValues) is var redacted
                        && !ReferenceEquals(redacted, item))
                        array[i] = redacted;
                }

                return array;

            case JsonValue value when value.TryGetValue<string>(out var text):
                var replaced = ReplaceAccountValues(text, accountValues, escaped: false);
                return string.Equals(replaced, text, StringComparison.Ordinal) ? value : JsonValue.Create(replaced);

            default:
                return node;
        }
    }

    private static string RedactForm(string form, IReadOnlyList<string> accountValues)
    {
        var fields = form.Split('&');
        for (var i = 0; i < fields.Length; i++)
        {
            var separator = fields[i].IndexOf('=');
            if (separator < 0)
                continue;

            var name = fields[i][..separator];
            if (IsSecretName(Uri.UnescapeDataString(name)))
            {
                fields[i] = $"{name}={Uri.EscapeDataString(Mask)}";
                continue;
            }

            // Re-encoded only when a value changed, so a timestamp keeps the form the upstream sent.
            var value = Uri.UnescapeDataString(fields[i][(separator + 1)..].Replace('+', ' '));
            var redacted = ReplaceAccountValues(value, accountValues, escaped: false);
            if (!string.Equals(redacted, value, StringComparison.Ordinal))
                fields[i] = $"{name}={Uri.EscapeDataString(redacted)}";
        }

        return string.Join('&', fields);
    }

    private static string RedactXmlElements(string body) =>
        XmlElement().Replace(body, match =>
        {
            var tag = match.Groups["tag"].Value;
            var localName = tag[(tag.IndexOf(':') + 1)..];
            return IsSecretName(localName)
                ? $"<{tag}{match.Groups["attributes"].Value}>{Mask}</{tag}>"
                : match.Value;
        });

    private static string ReplaceAccountValues(string text, IReadOnlyList<string> accountValues, bool escaped)
    {
        var result = text;
        foreach (var value in accountValues)
        {
            if (value.Length < MinimumAccountValueLength)
                continue;

            result = result.Replace(value, Mask, StringComparison.OrdinalIgnoreCase);
            if (escaped)
                result = result.Replace(Uri.EscapeDataString(value), Uri.EscapeDataString(Mask), StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    private static string Normalize(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is not ('-' or '_' or '.'))
                builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"<(?<tag>[A-Za-z_][\w:.-]*)(?<attributes>(?:\s[^<>]*)?)>(?<value>[^<]*)</\k<tag>\s*>")]
    private static partial Regex XmlElement();
}
