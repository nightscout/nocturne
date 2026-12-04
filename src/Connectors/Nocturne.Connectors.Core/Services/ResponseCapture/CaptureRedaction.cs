using System.Buffers;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nocturne.Connectors.Core.Services.ResponseCapture;

/// <summary>
/// The one place a captured response is redacted before it is kept: credentials by name, the account's
/// identity by value.
/// </summary>
/// <remarks>
/// A field is secret when its name, lowered and with <c>-</c>, <c>_</c> and <c>.</c> removed, is in
/// <see cref="SecretNames"/> or contains one of <see cref="SecretFragments"/>. Its whole value is
/// replaced, in JSON at any depth, in form fields, in XML elements (and in JSON an XML element holds,
/// as a SOAP result does) and in the URL's query. The account's
/// own values (<see cref="ConnectorCall.AccountValues"/>) are replaced wherever they appear, since an
/// upstream echoes them under names no list can anticipate. Every other value, clinical readings and
/// timestamps among them, is kept as the upstream sent it: answering questions about those is what a
/// capture is for. Response headers are not kept at all.
/// </remarks>
public static partial class CaptureRedaction
{
    public const string Mask = "[redacted]";

    /// <summary>What a capture keeps of a body that could not be redacted.</summary>
    public const string Unredactable = "[not kept: the body could not be redacted]";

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
        "session",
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

    private static readonly JsonWriterOptions Output = new()
    {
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
    /// <paramref name="uri"/>, which must be absolute, without user information, with every secret
    /// query value masked and every account value replaced.
    /// </summary>
    public static string RedactUrl(Uri uri, IReadOnlyList<string> accountValues)
    {
        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
        builder.Query = RedactForm(builder.Query.TrimStart('?'), accountValues);

        return ReplaceAccountValues(builder.Uri.AbsoluteUri, accountValues);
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

        if (LooksLikeJson(body) && TryRedactJson(body, accountValues) is { } json)
            return json;

        return ReplaceAccountValues(RedactXmlElements(body, accountValues), accountValues);
    }

    /// <summary>
    /// Read from the body rather than its media type: a JSON body that is not an object, an array or
    /// a string is a bare number or literal, which has nothing to redact.
    /// </summary>
    private static bool LooksLikeJson(string body)
    {
        var first = body.AsSpan().TrimStart();
        return first.Length > 0 && first[0] is '{' or '[' or '"';
    }

    /// <summary>
    /// The body redacted as JSON, or <c>null</c> when it is not JSON. Read as a document and written
    /// back value by value rather than through a mutable tree, which refuses an object that repeats a
    /// name. Every value that is not redacted is written as the upstream sent it; the whitespace
    /// between values is not kept. A string the document cannot decode (an escaped lone surrogate, as a
    /// JavaScript upstream writes when it cuts text inside an emoji) leaves nothing to keep but
    /// <see cref="Unredactable"/>.
    /// </summary>
    private static string? TryRedactJson(string body, IReadOnlyList<string> accountValues)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var buffer = new ArrayBufferWriter<byte>(body.Length);
            using (var writer = new Utf8JsonWriter(buffer, Output))
            {
                // A body that is one bare string is a session id or a token (Dexcom Share signs in that
                // way), never a reading.
                if (document.RootElement.ValueKind == JsonValueKind.String)
                    writer.WriteStringValue(Mask);
                else
                {
                    try
                    {
                        WriteRedacted(writer, document.RootElement, accountValues);
                    }
                    catch (InvalidOperationException)
                    {
                        return Unredactable;
                    }
                }
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, IReadOnlyList<string> accountValues)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSecretName(property.Name))
                        writer.WriteStringValue(Mask);
                    else
                        WriteRedacted(writer, property.Value, accountValues);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteRedacted(writer, item, accountValues);
                writer.WriteEndArray();
                break;

            case JsonValueKind.String when element.GetString() is { } text
                && ReplaceAccountValues(text, accountValues) is var replaced
                && !string.Equals(replaced, text, StringComparison.Ordinal):
                writer.WriteStringValue(replaced);
                break;

            default:
                writer.WriteRawValue(element.GetRawText());
                break;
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
            var value = Uri.UnescapeDataString(fields[i][(separator + 1)..].Replace('+', ' '));
            var redacted = IsSecretName(Uri.UnescapeDataString(name))
                ? Mask
                : ReplaceAccountValues(value, accountValues);

            // Re-encoded only when a value changed, so a timestamp keeps the form the upstream sent.
            if (!string.Equals(redacted, value, StringComparison.Ordinal))
                fields[i] = $"{name}={Uri.EscapeDataString(redacted)}";
        }

        return string.Join('&', fields);
    }

    private static string RedactXmlElements(string body, IReadOnlyList<string> accountValues) =>
        XmlElement().Replace(body, match =>
        {
            var tag = match.Groups["tag"].Value;
            var localName = tag[(tag.IndexOf(':') + 1)..];
            if (IsSecretName(localName))
                return $"<{tag}{match.Groups["attributes"].Value}>{Mask}</{tag}>";

            // A SOAP result carries its payload as a JSON object or array in one element (MyLife's
            // LoginResult holds the auth token so), which no element name marks as secret.
            var text = WebUtility.HtmlDecode(match.Groups["value"].Value);
            return text.AsSpan().TrimStart() is [ '{' or '[', ..]
                && TryRedactJson(text, accountValues) is { } json
                && !string.Equals(json, text, StringComparison.Ordinal)
                ? $"<{tag}{match.Groups["attributes"].Value}>{SecurityElement.Escape(json)}</{tag}>"
                : match.Value;
        });

    /// <summary>
    /// <paramref name="text"/> with every account value replaced, as written and as URL-escaped. A value
    /// of digits alone (a numeric patient id) is replaced only where it is a whole number, never as the
    /// digits of a reading, a timestamp or a serial.
    /// </summary>
    private static string ReplaceAccountValues(string text, IReadOnlyList<string> accountValues)
    {
        var result = text;
        foreach (var value in accountValues.Where(v => v.Length >= MinimumAccountValueLength))
        {
            if (value.All(char.IsAsciiDigit))
            {
                result = Regex.Replace(result, $"(?<![0-9]){value}(?![0-9])", Mask);
                continue;
            }

            result = result
                .Replace(value, Mask, StringComparison.OrdinalIgnoreCase)
                .Replace(Uri.EscapeDataString(value), Uri.EscapeDataString(Mask), StringComparison.OrdinalIgnoreCase);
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
