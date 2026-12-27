using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>The bolus-related records decomposed from a set of Tandem bolus events.</summary>
public sealed class TandemBolusResult
{
    public List<Bolus> Boluses { get; } = [];
    public List<CarbIntake> CarbIntakes { get; } = [];
    public List<BolusCalculation> BolusCalculations { get; } = [];

    /// <summary>
    /// The completed boluses left out because no delivered amount is known. Each holds only its time and the id a row
    /// stored of it has, for a move of that row, so it must never be published.
    /// </summary>
    public List<Bolus> WithoutAmount { get; } = [];

    /// <summary>
    /// Every dose the pump logged, each bolus once. One is unread when it is in no bolus of <see cref="Boluses"/>, whole
    /// or in part: a bolus or a part of one with no amount, one that names no bolus or no readable time, and an extended
    /// part with no completion of its bolus. One with no readable time has none here.
    /// </summary>
    public List<FeedRecord> Doses { get; } = [];

    /// <summary>The sequence number of each end of an extended part read without the completion of its bolus, by its key in <see cref="Doses"/>.</summary>
    public Dictionary<string, string> EndsAlone { get; } = [];

    /// <summary>
    /// The boluses of <see cref="Boluses"/> put together from some of their events alone, by legacy id, with what they lack.
    /// </summary>
    public Dictionary<string, BolusPart> InPart { get; } = [];

    /// <summary>
    /// The calculations of <see cref="BolusCalculations"/> whose first message was not read, which holds what went into them.
    /// </summary>
    public HashSet<BolusCalculation> CalculationsInPart { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The records dated at or after <paramref name="from"/>.</summary>
    public TandemBolusResult Since(DateTime from)
    {
        var since = new TandemBolusResult();
        since.Boluses.AddRange(Boluses.Where(record => record.Timestamp >= from));
        since.CarbIntakes.AddRange(CarbIntakes.Where(record => record.Timestamp >= from));
        since.BolusCalculations.AddRange(BolusCalculations.Where(record => record.Timestamp >= from));
        since.WithoutAmount.AddRange(WithoutAmount.Where(record => record.Timestamp >= from));
        since.Doses.AddRange(Doses.Where(dose => dose.At is null || dose.At >= from));
        foreach (var (key, sequence) in EndsAlone)
            since.EndsAlone[key] = sequence;
        foreach (var (id, part) in InPart)
            since.InPart[id] = part;
        since.CalculationsInPart.UnionWith(CalculationsInPart);
        return since;
    }
}

/// <summary>What the events a bolus was put together from did not say.</summary>
public enum BolusPart
{
    /// <summary>The request: whether the pump gave it by itself, its type and its programmed duration.</summary>
    Request,

    /// <summary>What the extended part gave.</summary>
    ExtendedEnd,
}

/// <summary>
/// Reassembles Tandem's multi-message bolus events (request messages 1–3, completion, and the
/// extended <c>BOLEX</c> activation and completion) into <see cref="Bolus"/>, <see cref="CarbIntake"/> and
/// <see cref="BolusCalculation"/> records, keyed by the pump's bolus id. Mirrors
/// <c>tconnectsync</c>'s <c>process_bolus.py</c>.
/// </summary>
public sealed class TandemBolusMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    private const string FirstRequest = "LID_BOLUS_REQUESTED_MSG1";
    private const string Completion = "LID_BOLUS_COMPLETED";
    private const string ExtendedCompletion = "LID_BOLEX_COMPLETED";

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>The bolus <paramref name="ev"/> belongs to, or <c>null</c> when it names none.</summary>
    internal static (long SequenceGroup, long BolusId)? BolusOf(TandemPumpEvent ev) =>
        ev.Raw("BolusID") is { } bolusId ? (ev.SequenceGroup, bolusId) : null;

    /// <summary>
    /// The boluses of <paramref name="events"/> that were requested before the pump date <paramref name="day"/>: the pump
    /// logs the first request message before every other event of a bolus, and these have an event by the end of that date and not that one.
    /// </summary>
    internal static HashSet<(long SequenceGroup, long BolusId)> RequestedBefore(DateTime day, IEnumerable<TandemPumpEvent> events) =>
        [.. ById(events)
            .Where(bolus => !bolus.Value.ContainsKey(FirstRequest)
                && bolus.Value.Values.Any(ev => ev.HasTime && TandemTimeResolver.WallClock(ev.RawTimestampSeconds).Date <= day.Date))
            .Select(bolus => bolus.Key)];

    private static Dictionary<(long SequenceGroup, long BolusId), Dictionary<string, TandemPumpEvent>> ById(
        IEnumerable<TandemPumpEvent> events)
    {
        var byId = new Dictionary<(long SequenceGroup, long BolusId), Dictionary<string, TandemPumpEvent>>();
        foreach (var ev in events)
        {
            if (BolusOf(ev) is not { } bolus)
                continue;
            if (!byId.TryGetValue(bolus, out var group))
                byId[bolus] = group = [];
            group[ev.Name] = ev;
        }

        return byId;
    }

    /// <summary>Whether <paramref name="ev"/> says that a bolus ended, which every dose has one of.</summary>
    internal static bool Completes(TandemPumpEvent ev) => ev.Name == Completion;

    /// <summary>The key of the dose <paramref name="ev"/> is of: that of its bolus, or its own when it names none.</summary>
    internal static string DoseKeyOf(TandemPumpKey pump, TandemPumpEvent ev) => BolusOf(ev) is { } bolus
        ? LegacyIds.Of("bolus", TandemMapHelpers.EventKey(pump, bolus.SequenceGroup, bolus.BolusId))
        : LegacyIds.Of("dose", TandemMapHelpers.EventKey(pump, ev));

    /// <param name="events">The bolus events, those with no readable time included: a request is read for what it says.</param>
    public TandemBolusResult Map(IEnumerable<TandemPumpEvent> events)
    {
        var result = new TandemBolusResult();
        var read = events.ToList();

        foreach (var unnamed in read.Where(ev => ev.Name is Completion or ExtendedCompletion && BolusOf(ev) is null))
            LeaveOut(unnamed, Amount(unnamed, "InsulinDelivered"));

        foreach (var ((sequenceGroup, bolusNumber), group) in ById(read))
        {
            var bolusKey = TandemMapHelpers.EventKey(pump, sequenceGroup, bolusNumber);
            group.TryGetValue(ExtendedCompletion, out var bolex);
            if (!group.TryGetValue(Completion, out var completed))
            {
                if (bolex is not null)
                {
                    LeaveOut(bolex, Amount(bolex, "InsulinDelivered"));
                    result.EndsAlone[DoseKeyOf(pump, bolex)] = bolex.SeqNum.ToString();
                }

                continue;
            }

            group.TryGetValue(FirstRequest, out var msg1);
            group.TryGetValue("LID_BOLUS_REQUESTED_MSG2", out var msg2);
            group.TryGetValue("LID_BOLUS_REQUESTED_MSG3", out var msg3);
            group.TryGetValue("LID_BOLEX_ACTIVATED", out var bolexStart);

            // The extended (BOLEX) completion carries the extended portion's own delivered and
            // requested amounts; both totals must include it so a combo bolus whose extended
            // portion was aborted early still shows programmed vs delivered consistently.
            var immediate = Amount(completed, "InsulinDelivered");
            var delivered = KnownTotal(immediate, Amount(bolex, "InsulinDelivered"));
            if (!completed.HasTime)
            {
                LeaveOut(completed, bolexStart is not null && bolex is null ? null : delivered);
                continue;
            }

            var (timestamp, utcOffset) = _clock.Resolve(completed);
            var correlationId = LegacyIds.GroupOf("bolus", bolusKey);

            // Record every contributing event's sequence number for provenance, as process_bolus.py does.
            var seqNums = string.Join(",", new[] { completed, msg1, msg2, msg3, bolexStart, bolex }
                .Where(e => e != null)
                .Select(e => e!.SeqNum.ToString()));

            var options = msg2?.EnumName("Options");
            var duration = msg2?.Num("Duration") ?? 0;
            var standardPercent = msg2?.Num("StandardPercent") ?? 100;
            var isExtended = bolexStart != null || bolex != null || duration > 0;

            // Until its end is read, the extended part is stored as it was programmed: a reader counts what that
            // gives by now, so insulin on board and the totals grow as it runs, and the end replaces it.
            var running = bolex is null && immediate is not null && duration > 0
                && duration <= Bolus.MaxExtendedDuration.TotalMinutes
                    ? Amount(bolexStart, "BolexSize")
                    : null;

            // Null while any part has no requested amount: the rest alone would read as a bolus that is complete.
            var requested = Amount(completed, "InsulinRequested")
                + (isExtended ? running ?? Amount(bolex, "InsulinRequested") : 0);
            var isAutomatic = options is "Automatic Bolus" or "Eating Soon Automatic Bolus";

            var bolusType = isExtended ? (standardPercent > 0 ? BolusType.Dual : BolusType.Square) : BolusType.Normal;

            var lacksPart = immediate is null || (bolex is not null && Amount(bolex, "InsulinDelivered") is null);
            result.Doses.Add(new FeedRecord(DoseKeyOf(pump, completed), timestamp, IsUnread: lacksPart));
            if (delivered is { } insulin)
            {
                if (msg1 is null)
                    result.InPart[LegacyIds.Of("bolus", bolusKey)] = BolusPart.Request;
                else if (isExtended && bolex is null)
                    result.InPart[LegacyIds.Of("bolus", bolusKey)] = BolusPart.ExtendedEnd;
                result.Boluses.Add(new Bolus
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    SyncIdentifier = LegacyIds.Of("bolus", bolusKey),
                    LegacyId = LegacyIds.Of("bolus", bolusKey),
                    Insulin = TandemMapHelpers.Round2(insulin + (running ?? 0)),
                    Programmed = Rounded(requested),
                    Delivered = running is null ? TandemMapHelpers.Round2(insulin) : null,
                    BolusType = bolusType,
                    Automatic = isAutomatic,
                    Kind = isAutomatic ? BolusKind.Algorithm : BolusKind.Manual,
                    Duration = Bolus.RanFor(
                        duration > 0 ? duration : null, Amount(bolex, "InsulinDelivered"), Amount(bolex, "InsulinRequested")),
                    // Left out while neither the size of the extended part nor what it gave is known: an immediate
                    // part equal to the whole would read as a bolus that is complete.
                    ImmediateInsulin = bolusType is BolusType.Dual && (running ?? Amount(bolex, "InsulinDelivered")) is not null
                        ? Rounded(immediate)
                        : null,
                    PumpRecordId = seqNums,
                    AdditionalProperties = BuildNotes(options, msg2),
                });
            }
            else
                result.WithoutAmount.Add(new Bolus
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    LegacyId = LegacyIds.Of("bolus", bolusKey),
                });

            var carbAmount = msg1?.Num("CarbAmount") ?? 0;
            if (carbAmount > 0)
                result.CarbIntakes.Add(new CarbIntake
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    SyncIdentifier = LegacyIds.Of("carb", bolusKey),
                    LegacyId = LegacyIds.Of("carb", bolusKey),
                    Carbs = carbAmount,
                });

            if (msg1 != null || msg3 != null)
            {
                var bg = msg1?.Num("BG") ?? 0;
                var (forCarbs, forCorrection) = Recommended(msg2, msg3, calculated: carbAmount > 0 || bg > 0);
                var calculation = new BolusCalculation
                {
                    Timestamp = timestamp,
                    UtcOffset = utcOffset,
                    Device = TandemMapHelpers.Source,
                    CorrelationId = correlationId,
                    LegacyId = LegacyIds.Of("boluscalc", bolusKey),
                    CarbInput = carbAmount > 0 ? carbAmount : null,
                    BloodGlucoseInput = bg > 0 ? bg : null,
                    InsulinOnBoard = msg1?.Num("IOB"),
                    CarbRatio = msg1?.Num("CarbRatio") is { } ratio and > 0 ? ratio : null,
                    InsulinRecommendation = BolusCalculation.WholeRecommendation(forCarbs, forCorrection),
                    InsulinRecommendationForCarbs = forCarbs,
                    InsulinRecommendationForCorrection = forCorrection,
                    InsulinProgrammed = Rounded(requested ?? Amount(msg3, "TotalBolusSize")),
                };
                result.BolusCalculations.Add(calculation);
                if (msg1 is null)
                    result.CalculationsInPart.Add(calculation);
            }
        }

        _logger.LogDebug(
            "Mapped {Boluses} boluses, {Carbs} carb intakes, {Calcs} bolus calculations from Tandem",
            result.Boluses.Count, result.CarbIntakes.Count, result.BolusCalculations.Count);
        return result;

        void LeaveOut(TandemPumpEvent ev, double? units) =>
            result.Doses.Add(new FeedRecord(DoseKeyOf(pump, ev), ev.HasTime ? _clock.ToUtc(ev) : null, IsUnread: units is not 0));
    }

    /// <summary>The units <paramref name="ev"/> names, or <c>null</c> when they are missing, negative or not finite.</summary>
    private static double? Amount(TandemPumpEvent? ev, string field) =>
        ev?.Num(field) is { } units and >= 0 and < double.PositiveInfinity ? units : null;

    /// <summary>
    /// The total delivered by the immediate and the extended part, or <c>null</c> when neither is known. With one part
    /// missing it is the known one, a lower bound: leaving it out would lose insulin the pump reported.
    /// </summary>
    private static double? KnownTotal(double? immediate, double? extended) =>
        immediate is null && extended is null ? null : (immediate ?? 0) + (extended ?? 0);

    /// <summary>
    /// <paramref name="read"/> with what it lacks taken from the <paramref name="stored"/> row of the same bolus, where each
    /// holds an event the other does not: one the request, the other the end of the extended part.
    /// </summary>
    internal static Bolus Together(Bolus read, Bolus stored, BolusPart lacks)
    {
        var (request, amounts) = lacks is BolusPart.Request ? (stored, read) : (read, stored);
        var immediate = amounts.BolusType is BolusType.Square ? 0 : amounts.ImmediateInsulin;
        read.Duration = Bolus.RanFor(request.Duration, amounts.Insulin - immediate, amounts.Programmed - immediate);
        (read.Insulin, read.Delivered, read.Programmed) = (amounts.Insulin, amounts.Delivered, amounts.Programmed);
        (read.Automatic, read.Kind, read.BolusType) = (request.Automatic, request.Kind, request.BolusType);
        read.AdditionalProperties = request.AdditionalProperties;
        read.ImmediateInsulin = request.BolusType is BolusType.Dual ? immediate : null;
        read.PumpRecordId = string.Join(',', $"{read.PumpRecordId},{stored.PumpRecordId}"
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct());
        return read;
    }

    /// <summary>
    /// What the pump's calculator recommended for carbs and for a correction. Its total field is not that: it is the
    /// size the person asked for, with the change they made to it.
    /// </summary>
    /// <remarks>
    /// The correction already has the insulin on board taken off: a captured bolus at 151 mg/dL with 1.18 U on board has a
    /// correction of 0. The parts are unknown, not 0, when the calculator had nothing to work with (a quick bolus), and so
    /// is a correction of 0 that the person declined, since the pump recommended one.
    /// </remarks>
    private static (double? ForCarbs, double? ForCorrection) Recommended(
        TandemPumpEvent? msg2, TandemPumpEvent? msg3, bool calculated)
    {
        var forCarbs = Amount(msg3, "FoodBolusSize");
        var forCorrection = msg3?.Num("CorrectionBolusSize") is { } units && double.IsFinite(units) ? units : (double?)null;
        if (!calculated && forCarbs is null or 0 && forCorrection is null or 0)
            return (null, null);

        return (forCarbs, forCorrection == 0 && IsYes(msg2, "DeclinedCorrection") ? null : forCorrection);
    }

    private static bool IsYes(TandemPumpEvent? ev, string field) =>
        ev?.EnumName(field)?.StartsWith("\"Yes\"", StringComparison.Ordinal) == true;

    private static double? Rounded(double? units) =>
        units is { } known ? TandemMapHelpers.Round2(known) : null;

    private static Dictionary<string, object?>? BuildNotes(string? options, TandemPumpEvent? msg2)
    {
        var notes = new List<string>();
        if (!string.IsNullOrEmpty(options))
            notes.Add(options);
        if (IsYes(msg2, "UserOverride"))
            notes.Add("(Override)");
        if (IsYes(msg2, "DeclinedCorrection"))
            notes.Add("(Declined Correction)");

        return notes.Count > 0
            ? new Dictionary<string, object?> { ["notes"] = string.Join(" ", notes) }
            : null;
    }
}
