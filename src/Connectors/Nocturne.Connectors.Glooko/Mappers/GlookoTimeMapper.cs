using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Connectors.Glooko.Mappers;

public class GlookoTimeMapper
{
    private readonly GlookoConnectorConfiguration _config;
    private readonly ILogger _logger;
    private TimezoneTimeline? _timeline;

    public GlookoTimeMapper(GlookoConnectorConfiguration config, ILogger logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    ///     Supplies the tenant's timezone timeline for this sync. When set, fake-UTC timestamps are
    ///     converted per the zone in effect at each instant (honouring DST and travel/relocation).
    ///     When unset, the legacy single <see cref="GlookoConnectorConfiguration.TimezoneOffset"/> applies.
    /// </summary>
    public void UseTimeline(TimezoneTimeline timeline) => _timeline = timeline;

    public DateTime GetCorrectedGlookoTime(DateTime rawDate)
    {
        // Glooko stores fake UTC (local wall-clock stamped as UTC). The timeline interprets that
        // wall-clock in the zone in effect at the time; without one, fall back to the static offset.
        if (_timeline is { } timeline)
            return timeline.ToUtc(rawDate);

        return DateTime.SpecifyKind(rawDate.AddHours(-_config.TimezoneOffset), DateTimeKind.Utc);
    }

    /// <inheritdoc cref="TimezoneTimeline.SecondShowing"/>
    public DateTime? SecondShowing(DateTime rawDate) => _timeline?.SecondShowing(rawDate);

    /// <inheritdoc cref="TimezoneTimeline.SecondShowingInZone"/>
    public DateTime? SecondShowingInZone(DateTime rawDate) => _timeline?.SecondShowingInZone(rawDate);

    /// <summary>Whether two basals can have the id of <paramref name="raw"/>: that time came twice, or the pump's <paramref name="clock"/> did.</summary>
    public bool BasalCameTwice(DateTime raw, DateTime clock) =>
        SecondShowingInZone(raw) is not null || SecondShowing(clock) is not null;

    /// <summary>
    ///     Converts a real UTC timestamp back to Glooko's fake-UTC format
    ///     (local time with Z suffix) for use in API request parameters.
    ///     This is the reverse of <see cref="GetCorrectedGlookoTime(DateTime)"/>.
    /// </summary>
    public DateTime ToGlookoTime(DateTime utcTime)
    {
        if (_timeline is { } timeline)
            return timeline.ToLocal(utcTime);

        return utcTime.AddHours(_config.TimezoneOffset);
    }

    public DateTime GetCorrectedGlookoTime(long unixSeconds)
    {
        var rawUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
        return GetCorrectedGlookoTime(rawUtc);
    }

    /// <summary>
    ///     The two times of a V2 basal, or null when Glooko sent neither. It starts at the pump's when there is one, as
    ///     <see cref="GetRawGlookoDate"/> reads a bolus, so the insulin of one pump is on one clock. Its id holds the
    ///     general <c>timestamp</c>, which the stored ones are known by, and the pump's when there is no other.
    /// </summary>
    public static (DateTime Id, DateTime Start)? BasalTimes(string? timestamp, string? pumpTimestamp)
    {
        var general = Parse(timestamp);
        var pump = Parse(pumpTimestamp);
        return (general ?? pump, pump ?? general) is ({ } id, { } start) ? (id, start) : null;

        static DateTime? Parse(string? time) =>
            DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
    }

    /// <summary>A time read as UTC, or null when it cannot be read. Whether Glooko meant UTC is for the caller to know.</summary>
    public static DateTime? ParseUtc(string? time) =>
        DateTime.TryParse(
            time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    public DateTime GetRawGlookoDate(string timestamp, string? pumpTimestamp)
    {
        var dateString = !string.IsNullOrWhiteSpace(pumpTimestamp) ? pumpTimestamp : timestamp;

        if (string.IsNullOrWhiteSpace(dateString))
        {
            _logger.LogWarning("Received empty timestamp and pumpTimestamp from Glooko");
            throw new ArgumentException("Both timestamp and pumpTimestamp are empty or whitespace");
        }

        if (!DateTime.TryParse(
                dateString,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedDate))
        {
            _logger.LogWarning("Failed to parse Glooko date string: '{DateString}'", dateString);
            throw new FormatException($"Unable to parse date string: {dateString}");
        }

        return parsedDate;
    }
}