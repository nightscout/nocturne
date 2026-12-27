using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Telemetry;

namespace Nocturne.API.Services.Telemetry;

/// <summary>
/// The usage report a server sends to the Nocturne project once a day. The names, the order and the
/// values are the receiver's contract; a null field is left out. The privacy page of the web app
/// (<c>routes/(legal)/privacy</c>) and <c>usage-report.svx</c> in the portal docs state every field.
/// </summary>
public sealed record UsageReport
{
    public const int CurrentSchema = 1;

    /// <summary>The largest body the receiver takes, in bytes.</summary>
    public const int MaxBytes = 256 * 1024;

    // Indented, because the admin page shows the text as it was sent.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        NewLine = "\n",
    };

    public int Schema { get; init; } = CurrentSchema;

    public required Guid Id { get; init; }

    public required string Version { get; init; }

    public required int ActiveTenants { get; init; }

    public string? Domain { get; init; }

    public string? InstallType { get; init; }

    public IReadOnlyDictionary<string, int>? Connectors { get; init; }

    public IReadOnlyDictionary<string, int>? Uploaders { get; init; }

    public IReadOnlyList<UsageReportPageViews>? PageViews { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// This report with the page views of the longest run of whole days, from the oldest, that keeps the
    /// body within <paramref name="maxBytes"/>, and the last of those days; null when not one day fits.
    /// </summary>
    public (UsageReport Report, DateOnly? Through) WithPageViews(
        IReadOnlyCollection<PageViewCount> counts, int maxBytes = MaxBytes)
    {
        var report = this with { PageViews = [] };
        DateOnly? through = null;
        foreach (var day in counts.GroupBy(c => c.Date).OrderBy(d => d.Key))
        {
            var longer = report with
            {
                PageViews =
                [
                    .. report.PageViews!,
                    .. day.OrderBy(c => c.RouteId, StringComparer.Ordinal)
                        .Select(c => new UsageReportPageViews(c.Date, c.RouteId, c.Count)),
                ],
            };
            if (Encoding.UTF8.GetByteCount(longer.ToJson()) > maxBytes)
                break;
            (report, through) = (longer, day.Key);
        }

        return (report, through);
    }
}

/// <summary>How often <paramref name="Page"/> was opened on the UTC day <paramref name="Date"/>.</summary>
public sealed record UsageReportPageViews(DateOnly Date, string Page, long Count);
