using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Maps the two SSV2 weight feeds to <see cref="BodyWeight"/> records:
///     <c>weights</c> (manual / HealthKit — <c>value</c> in <b>grams</b>) and
///     <c>validic/weights</c> (third-party — <c>weight</c> already in <b>kilograms</b>, with optional BMI).
///     Both normalize to <see cref="BodyWeight.WeightKg"/> (kilograms). Records are keyed on their stable
///     Glooko guid via a deterministic GUID <see cref="BodyWeight.Id"/> so re-syncs upsert in place rather
///     than duplicate; soft-delete aware; non-positive weights skipped.
/// </summary>
public class GlookoBodyWeightMapper(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly GlookoTimeMapper _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>Maps the manual/HealthKit <c>weights</c> feed. <c>value</c> is grams → divided by 1000 for kg.</summary>
    public List<BodyWeight> MapSsv2Weights(IReadOnlyList<GlookoSsv2Weight> weights)
    {
        var results = new List<BodyWeight>();

        foreach (var w in ConnectorFaults.NonNullRecords(weights, _logger, _connectorSource, "SSV2 weight"))
        {
            try
            {
                if (w.SoftDeleted) continue;

                var weightKg = Kilograms(w);
                if (weightKg <= 0) continue;

                results.Add(BuildWeight(RawTime(w), weightKg, IdOf(w)));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 weight {Guid}", _connectorSource, w.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} body weights from SSV2 weights feed", _connectorSource, results.Count);

        return results;
    }

    /// <summary>Maps the third-party <c>validic/weights</c> feed. <c>weight</c> is already kilograms — no conversion.</summary>
    public List<BodyWeight> MapSsv2ValidicWeights(IReadOnlyList<GlookoSsv2ValidicWeight> weights)
    {
        var results = new List<BodyWeight>();

        foreach (var w in ConnectorFaults.NonNullRecords(weights, _logger, _connectorSource, "SSV2 Validic weight"))
        {
            try
            {
                if (w.SoftDeleted || w.Weight is not > 0) continue;

                results.Add(BuildWeight(RawTime(w), Kilograms(w), IdOf(w)));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 validic weight {Guid}", _connectorSource, w.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} body weights from SSV2 validic/weights feed", _connectorSource, results.Count);

        return results;
    }

    /// <summary>The ids of the body weights that Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(
        IReadOnlyList<GlookoSsv2Weight> weights, IReadOnlyList<GlookoSsv2ValidicWeight> validicWeights) =>
        GlookoDeletions.RowIds(weights, IdOf).Union(GlookoDeletions.RowIds(validicWeights, IdOf)).ToHashSet(StringComparer.Ordinal);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2Weight?> weights) => GlookoDeletions.UnsettledFrom(weights, RawTime);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2ValidicWeight?> weights) => GlookoDeletions.UnsettledFrom(weights, RawTime);

    private DateTime RawTime(GlookoSsv2Weight weight) => _timeMapper.GetRawGlookoDate(weight.Timestamp ?? string.Empty, null);

    private DateTime RawTime(GlookoSsv2ValidicWeight weight) => _timeMapper.GetRawGlookoDate(weight.Timestamp ?? string.Empty, null);

    private static decimal Kilograms(GlookoSsv2Weight weight) => (weight.Value / 1000.0).ToDecimal();

    private static decimal Kilograms(GlookoSsv2ValidicWeight weight) => (weight.Weight ?? 0).ToDecimal();

    private string IdOf(GlookoSsv2Weight weight) =>
        IdOf("ssv2_weight", weight.Guid, () => RawTime(weight), Kilograms(weight));

    private string IdOf(GlookoSsv2ValidicWeight weight) =>
        IdOf("ssv2_validic_weight", weight.Guid, () => RawTime(weight), Kilograms(weight));

    private static string IdOf(string eventType, string? guid, Func<DateTime> rawTime, decimal weightKg) =>
        GlookoHealthIds.Derive(
            eventType, !string.IsNullOrEmpty(guid) ? guid : $"{eventType}:{rawTime().Ticks}:{weightKg}").ToString();

    private BodyWeight BuildWeight(DateTime rawTimestamp, decimal weightKg, string id) =>
        new()
        {
            Id = id,
            Mills = _timeMapper.GetCorrectedGlookoTime(rawTimestamp).ToMills(),
            WeightKg = weightKg,
            Device = _connectorSource,
            EnteredBy = _connectorSource,
        };
}

/// <summary>
///     Shared deterministic-id derivation for the connector's health/biometric records (BodyWeight,
///     StepCount, HeartRate). The upsert key is a real GUID carried in the model's <c>Id</c>, which
///     round-trips through the entity mapper to the primary key, so rows stored before a sync identifier
///     existed keep matching. The entity <c>OriginalId</c> column only accepts 24-char Mongo ObjectIds.
/// </summary>
internal static class GlookoHealthIds
{
    /// <summary>UUIDv5 (SHA-1, name-based) from connector namespace + record type + stable key.</summary>
    public static Guid Derive(string eventType, string key)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes($"glooko-health:{eventType}:{key}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
