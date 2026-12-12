using System.Reflection;
using System.Text.Json.Serialization;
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
    private readonly HtmlSanitizer _htmlSanitizer;
    private readonly TimeProvider _time;
    private readonly ILogger<DocumentProcessingService> _logger;

    public DocumentProcessingService(TimeProvider timeProvider, ILogger<DocumentProcessingService> logger)
    {
        _time = timeProvider;
        _logger = logger;
        _htmlSanitizer = new HtmlSanitizer();

        // Configure allowed tags and attributes - similar to legacy Nightscout purifier
        _htmlSanitizer.AllowedTags.Clear();
        _htmlSanitizer.AllowedTags.Add("img");
        _htmlSanitizer.AllowedTags.Add("b");
        _htmlSanitizer.AllowedTags.Add("i");
        _htmlSanitizer.AllowedTags.Add("u");
        _htmlSanitizer.AllowedTags.Add("strong");
        _htmlSanitizer.AllowedTags.Add("em");
        _htmlSanitizer.AllowedTags.Add("a");
        _htmlSanitizer.AllowedTags.Add("br");
        _htmlSanitizer.AllowedTags.Add("p");
        _htmlSanitizer.AllowedTags.Add("span");
        _htmlSanitizer.AllowedTags.Add("div");

        // Remove dangerous attributes
        _htmlSanitizer.AllowedAttributes.Clear();
        _htmlSanitizer.AllowedAttributes.Add("class");
        _htmlSanitizer.AllowedAttributes.Add("style");
        _htmlSanitizer.AllowedAttributes.Add("title");
        _htmlSanitizer.AllowedAttributes.Add("alt");

        // Remove javascript: and other dangerous schemes
        _htmlSanitizer.AllowedSchemes.Clear();
        _htmlSanitizer.AllowedSchemes.Add("http");
        _htmlSanitizer.AllowedSchemes.Add("https");
        _htmlSanitizer.AllowedSchemes.Add("mailto");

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
            // Process timestamp and timezone
            ProcessTimestamp(document);

            // Sanitize HTML content in all sanitizable fields
            var sanitizableFields = document.GetSanitizableFields();
            foreach (var field in sanitizableFields)
            {
                if (!string.IsNullOrWhiteSpace(field.Value))
                {
                    var sanitized = SanitizeHtml(field.Value);
                    document.SetSanitizedField(field.Key, sanitized);
                }
            }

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
        if (string.IsNullOrWhiteSpace(htmlContent))
        {
            return string.Empty;
        }

        try
        {
            var sanitized = _htmlSanitizer.Sanitize(htmlContent);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Sanitized HTML content: {Original} -> {Sanitized}",
                    htmlContent.Substring(0, Math.Min(htmlContent.Length, 50)),
                    sanitized.Substring(0, Math.Min(sanitized.Length, 50))
                );
            }
            return sanitized;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sanitize HTML content: {Content}", htmlContent);
            return string.Empty;
        }
    }

    /// <inheritdoc />
    public void SanitizeNamed(IProcessableDocument document, IReadOnlyCollection<string> named)
    {
        foreach (var (property, value) in document.GetSanitizableFields())
        {
            var wire = document.GetType().GetProperty(property)?.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property;
            if (named.Contains(wire))
                document.SetSanitizedField(property, SanitizeHtml(value));
        }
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

        var sanitizableFields = entry.GetSanitizableFields();
        foreach (var field in sanitizableFields)
        {
            if (!string.IsNullOrEmpty(field.Value))
            {
                entry.SetSanitizedField(field.Key, SanitizeHtml(field.Value));
            }
        }

        return entry;
    }

    /// <inheritdoc />
    public Treatment ProcessTreatment(Treatment treatment)
    {
        ProcessTimestamp(treatment);

        var sanitizableFields = treatment.GetSanitizableFields();
        foreach (var field in sanitizableFields)
        {
            if (!string.IsNullOrEmpty(field.Value))
            {
                treatment.SetSanitizedField(field.Key, SanitizeHtml(field.Value));
            }
        }

        return treatment;
    }
}
