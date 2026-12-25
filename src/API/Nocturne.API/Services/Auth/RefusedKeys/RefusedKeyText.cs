using System.Globalization;
using System.Text;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Auth.RefusedKeys;

/// <summary>
/// The text of refused keys: what a sender's own words are reduced to, and the English message of the
/// v1 list. The app words its notice from the metadata.
/// </summary>
internal static class RefusedKeyText
{
    internal const string LegacyTitle = "Failed authentication";

    internal const int MaxAppLength = 64;

    /// <summary>
    /// <paramref name="text"/> without the characters that change how the text around them is shown:
    /// controls, line breaks and format characters such as a direction override. Null when nothing is left.
    /// </summary>
    internal static string? Plain(string? text)
    {
        if (text is null)
            return null;

        var plain = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                plain.Append(c);
        }

        return plain.ToString().Trim() is { Length: > 0 } left ? left : null;
    }

    internal static string? AppOf(string? userAgent) =>
        DeviceLabel.FromUserAgent(Plain(userAgent)) is { } app ? ColumnText.Fit(app, MaxAppLength) : null;

    internal static AdminNotification LegacyNotification(RefusedKeyNotice notice) => new()
    {
        Title = LegacyTitle,
        Message = LegacyMessage(notice),
        Count = notice.Count,
        LastRecorded = notice.LastRefusedAt.ToUnixTimeMilliseconds(),
        Persistent = false,
    };

    /// <remarks>
    /// NIGHTSCOUT-COMPAT: the first two sentences are Nightscout's (<c>lib/authorization/index.js</c>).
    /// Its page renders the message as HTML, so nothing a sender chose may hold markup.
    /// </remarks>
    private static string LegacyMessage(RefusedKeyNotice notice)
    {
        var address = notice.Lines.Select(line => line.Source.Address).FirstOrDefault() ?? "unknown";
        var sentences = new List<string>
        {
            $"A device at IP address {address} attempted authenticating with Nightscout with wrong credentials. "
            + "Check if you have an uploader setup with wrong API_SECRET or token?",
            $"Refused requests: {notice.Count.ToString(CultureInfo.InvariantCulture)}.",
        };
        sentences.AddRange(notice.Lines.Select(LineText));
        return string.Concat(string.Join(' ', sentences).Where(c => c is not ('<' or '>' or '&')));
    }

    private static string LineText(RefusedKeyLine line)
    {
        var times = line.Count == 1 ? "1 time" : $"{line.Count.ToString(CultureInfo.InvariantCulture)} times";
        var key = KeyText(line.Source.Kind) + (line.Source.Label is { } label ? $" {label}" : "");
        string?[] parts = [line.Source.Address, line.Source.App, key];
        return $"Refused {times}: {string.Join(", ", parts.Where(part => part is not null))}.";
    }

    private static string KeyText(RefusedKeyKind kind) => kind switch
    {
        RefusedKeyKind.UnknownKey => "unknown key",
        RefusedKeyKind.RevokedKey => "revoked key",
        RefusedKeyKind.ExpiredKey => "expired key",
        RefusedKeyKind.RevokedAppConnection => "revoked app connection",
        RefusedKeyKind.ExpiredAppConnection => "expired app connection",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
