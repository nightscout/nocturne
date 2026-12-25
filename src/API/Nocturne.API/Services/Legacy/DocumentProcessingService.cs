using AngleSharp.Dom;
using Ganss.Xss;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy;

/// <summary>
/// Processes incoming Nightscout documents before they are persisted. Responsibilities include
/// HTML sanitization of free-text fields (using a Ganss.Xss allowlist that mirrors the legacy
/// Nightscout purifier), mills/timestamp normalization, and identifier generation.
/// </summary>
/// <seealso cref="IDocumentProcessingService"/>
public class DocumentProcessingService : IDocumentProcessingService
{
    private static readonly string[] AllowedTags =
    [
        "address", "article", "aside", "footer", "header",
        "h1", "h2", "h3", "h4", "h5", "h6", "hgroup",
        "main", "nav", "section",
        "blockquote", "dd", "div", "dl", "dt", "figcaption", "figure",
        "hr", "li", "menu", "ol", "p", "pre", "ul",
        "a", "abbr", "b", "bdi", "bdo", "br", "cite", "code", "data", "dfn",
        "em", "i", "kbd", "mark", "q",
        "rb", "rp", "rt", "rtc", "ruby",
        "s", "samp", "small", "span", "strong", "sub", "sup", "time", "u", "var", "wbr",
        "caption", "col", "colgroup", "table", "tbody", "td", "tfoot", "th",
        "thead", "tr",
        "img",
    ];

    private static readonly Dictionary<string, string[]> AllowedAttributes = new()
    {
        ["a"] = ["href", "name", "target"],
        ["img"] = ["src", "srcset", "alt", "title", "width", "height", "loading"],
    };

    private static readonly string[] AllowedSchemes = ["http", "https", "ftp", "mailto", "tel"];

    private static readonly HashSet<string> DroppedWithContents = ["script", "style", "textarea", "option", "xmp"];

    private readonly HtmlSanitizer _htmlSanitizer;
    private readonly TimeProvider _time;
    private readonly ILogger<DocumentProcessingService> _logger;

    public DocumentProcessingService(TimeProvider timeProvider, ILogger<DocumentProcessingService> logger)
    {
        _time = timeProvider;
        _logger = logger;
        _htmlSanitizer = new HtmlSanitizer { KeepChildNodes = true };

        _htmlSanitizer.AllowedTags.Clear();
        foreach (var tag in AllowedTags)
        {
            _htmlSanitizer.AllowedTags.Add(tag);
        }

        _htmlSanitizer.AllowedAttributes.Clear();
        foreach (var attribute in AllowedAttributes.Values.SelectMany(names => names).Distinct())
        {
            _htmlSanitizer.AllowedAttributes.Add(attribute);
        }

        _htmlSanitizer.AllowedSchemes.Clear();
        foreach (var scheme in AllowedSchemes)
        {
            _htmlSanitizer.AllowedSchemes.Add(scheme);
        }

        _htmlSanitizer.RemovingTag += (_, e) =>
        {
            if (DroppedWithContents.Contains(e.Tag.LocalName))
            {
                e.Tag.InnerHtml = string.Empty;
            }
        };
        _htmlSanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is not IElement element)
            {
                return;
            }

            var allowed = AllowedAttributes.TryGetValue(element.LocalName, out var names) ? names : [];
            foreach (var attribute in element.Attributes.Where(a => !allowed.Contains(a.Name)).ToList())
            {
                element.RemoveAttribute(attribute.NamespaceUri, attribute.LocalName);
            }
        };

        _ = _htmlSanitizer.Sanitize("<b>warmup</b>");
    }

    /// <inheritdoc />
    public IEnumerable<T> ProcessDocuments<T>(
        IEnumerable<T> documents
    )
        where T : IProcessableDocument
    {
        _logger.LogDebug(
            "Processing {Count} documents of type {Type}",
            documents.Count(),
            typeof(T).Name
        );

        var processedDocuments = new List<T>();

        foreach (var document in documents)
        {
            ProcessTimestamp(document);

            PurifyDocument(document);

            processedDocuments.Add(document);
        }

        _logger.LogDebug(
            "Processed {Count} documents of type {Type}",
            processedDocuments.Count,
            typeof(T).Name
        );

        return processedDocuments;
    }

    /// <inheritdoc />
    public string SanitizeHtml(string? htmlContent)
    {
        if (htmlContent is null)
        {
            return string.Empty;
        }

        if (!HoldsPossibleMarkup(htmlContent))
        {
            return htmlContent;
        }

        try
        {
            var sanitized = _htmlSanitizer.Sanitize(htmlContent);
            return HtmlEntityDecoder.Decode(sanitized) == HtmlEntityDecoder.Decode(htmlContent) ? htmlContent : sanitized;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DomException)
        {
            _logger.LogWarning(ex, "Failed to sanitize HTML content: {Content}", htmlContent);
            return string.Empty;
        }
    }

    private static bool HoldsPossibleMarkup(string text)
    {
        for (var i = text.IndexOf('<'); i >= 0 && i + 1 < text.Length; i = text.IndexOf('<', i + 1))
        {
            var next = text[i + 1];
            if (next is '!' or '/' or '?' || char.IsAsciiLetter(next))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 gives a document one 64 KiB budget for the length of every string
    /// that holds markup and refuses the write past it, and refuses a document of over 10,240 objects or 51,200
    /// properties. Nocturne has neither limit: it sanitizes every string, as request body limits already bound
    /// the size. It refuses only a document nested deeper than 15.0.9's 1,024 levels.
    /// </remarks>
    public void PurifyDocument(object document)
    {
        RemoveCredentials(document);
        StoredStrings.Rewrite(document, SanitizeHtml);
    }

    private static void RemoveCredentials(object document)
    {
        if (StoredStrings.TakeUnknown(document, UploadedCredentials.Names) is { Count: > 0 } taken
            && document is ProcessableDocumentBase sent)
            sent.NoteTakenCredentials(taken);
    }

    /// <inheritdoc />
    public void PurifyDocuments(IEnumerable<object> documents)
    {
        foreach (var document in documents)
            PurifyDocument(document);
    }

    /// <inheritdoc />
    public void SanitizeNamed(object document, IReadOnlyCollection<string> named)
    {
        RemoveCredentials(document);
        StoredStrings.RewriteNamed(document, named, SanitizeHtml);
    }

    /// <inheritdoc />
    public void ProcessTimestamp(IProcessableDocument document)
    {
        try
        {
            var hasExplicitMills = document.Mills > 0;

            if (string.IsNullOrWhiteSpace(document.CreatedAt))
            {
                if (hasExplicitMills)
                {
                    UseOwnTime(document);
                }
                else
                {
                    SetToNow(document);
                }
            }
            else if (!UploaderTimestamp.TryParse(document.CreatedAt, out var parsed, out var zone))
            {
                KeepOwnTimeOrNow(document, hasExplicitMills);
            }
            // A created_at that names no offset never moves a held time, and Nightscout 15.0.9 never
            // reads created_at for an entry's time or offset at all.
            else if (hasExplicitMills && (zone != TimestampZone.Offset || document is Entry))
            {
                UseOwnTime(document);
            }
            else
            {
                ApplyCreatedAt(document, parsed, zone);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Error processing timestamp for document: {Timestamp}",
                document.CreatedAt
            );
            SetToNow(document);
        }
    }

    private static void ApplyCreatedAt(
        IProcessableDocument document,
        DateTimeOffset parsed,
        TimestampZone zone
    )
    {
        document.Mills = parsed.ToUnixTimeMilliseconds();
        UseOwnTime(document);
        if (zone != TimestampZone.None)
        {
            document.UtcOffset = (int)parsed.Offset.TotalMinutes;
        }
    }

    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 dates a treatment whose <c>created_at</c> does not parse
    /// now, whatever <c>mills</c> or <c>date</c> it holds. A re-sent dose dated now could count twice
    /// in insulin on board, so a record that holds a time of its own keeps it, and only one with no
    /// time is dated now.
    /// </remarks>
    private void KeepOwnTimeOrNow(IProcessableDocument document, bool hasExplicitMills)
    {
        _logger.LogWarning("Invalid timestamp format: {Timestamp}", document.CreatedAt);
        if (hasExplicitMills)
        {
            UseOwnTime(document);
        }
        else
        {
            SetToNow(document);
        }
    }

    /// <summary>
    /// Mills fixes the instant, so it is read as UTC unless the client sent its own
    /// <c>utcOffset</c> (AAPS and Loop send <c>date</c> and <c>utcOffset</c> with no <c>created_at</c>).
    /// </summary>
    private static void UseOwnTime(IProcessableDocument document)
    {
        document.CreatedAt = IsoTimestamp.Format(
            DateTimeOffset.FromUnixTimeMilliseconds(document.Mills)
        );
        document.UtcOffset ??= 0;
    }

    private void SetToNow(IProcessableDocument document)
    {
        var now = _time.GetUtcNow();
        document.CreatedAt = IsoTimestamp.Format(now);
        document.Mills = now.ToUnixTimeMilliseconds();
        document.UtcOffset = 0;
    }

    /// <inheritdoc />
    public Entry ProcessEntry(Entry entry)
    {
        ProcessTimestamp(entry);
        PurifyDocument(entry);
        return entry;
    }

    /// <inheritdoc />
    public Treatment ProcessTreatment(Treatment treatment)
    {
        ProcessTimestamp(treatment);
        PurifyDocument(treatment);
        return treatment;
    }
}
