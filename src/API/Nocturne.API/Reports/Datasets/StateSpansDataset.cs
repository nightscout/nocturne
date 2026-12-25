using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

/// <summary>A kind of state span the <c>state_spans</c> dataset reads, as the dashboard chart's lanes draw them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportSpanKind>))]
internal enum ReportSpanKind
{
    [Description("Pump modes")]
    [EnumMember(Value = "pump_mode"), JsonStringEnumMemberName("pump_mode")]
    PumpMode,

    [Description("Profiles")]
    [EnumMember(Value = "profile"), JsonStringEnumMemberName("profile")]
    Profile,

    [Description("Overrides")]
    [EnumMember(Value = "override"), JsonStringEnumMemberName("override")]
    Override,

    [Description("Activities")]
    [EnumMember(Value = "activity"), JsonStringEnumMemberName("activity")]
    Activity,

    [Description("Temp basals")]
    [EnumMember(Value = "temp_basal"), JsonStringEnumMemberName("temp_basal")]
    TempBasal,

    [Description("Temporary targets")]
    [EnumMember(Value = "temporary_target"), JsonStringEnumMemberName("temporary_target")]
    TemporaryTarget,

    [Description("Pump connection")]
    [EnumMember(Value = "pump_connectivity"), JsonStringEnumMemberName("pump_connectivity")]
    PumpConnectivity,

    [Description("Data left out")]
    [EnumMember(Value = "data_exclusion"), JsonStringEnumMemberName("data_exclusion")]
    DataExclusion,

    [Description("Motion")]
    [EnumMember(Value = "motion"), JsonStringEnumMemberName("motion")]
    Motion,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StateSpansParameters : ReportDatasetParameters
{
    public const string Name = "state_spans";

    [Description("The kinds to read. Optional; when missing, the kinds the dashboard chart draws: pump_mode, profile, override, activity and temp_basal.")]
    [DisplayName("Kinds")]
    [Length(1, 9)]
    public IReadOnlyList<ReportSpanKind>? Kinds { get; init; }
}

/// <summary>
/// The state spans the dashboard chart draws in its lanes (pump modes, profiles, overrides,
/// activities and temp basals), read through the chart's own stages (<see cref="ReportRunCache.ChartAsync"/>)
/// and redacted as its endpoint redacts: a kind whose scope the token lacks is left out and named. The kinds the
/// chart does not draw (temporary targets, pump connection, data left out, motion) are read from the state spans
/// themselves, each under its category's read scope (<see cref="StateSpanReadScopeGuard"/>).
/// </summary>
internal sealed class StateSpansDataset : ReportDataset<StateSpansParameters>
{
    public const int Budget = 2000;

    public override string Label => "State spans";

    public override string Description => "Pump modes, profiles, overrides, activities, temp basals, temporary targets, pump connection, data left out and motion, each from its start to its end.";

    public override string RequiredScope => Scope.TreatmentsRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("kind", "Kind", ReportFieldKind.Category, null, "Pump mode, Profile, Override, Activity, Temp basal, Temporary target, Pump connection, Data left out or Motion: the lane the span is drawn in."),
        new("label", "Name", ReportFieldKind.Category, null, "The mode, profile, override, activity, target, connection state or motion, or a temp basal's rate.", ColorField: "color"),
        new("start", "Start", ReportFieldKind.Time, null, "When the span starts, Unix milliseconds."),
        new("end", "End", ReportFieldKind.Time, null, "When the span ends, Unix milliseconds; the end of the range for a span still running."),
        new("color", "Color", ReportFieldKind.Category, null, "The span's theme color. It is drawn in this color."),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Spans];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark == ReportMark.Spans
        ? new ReportLayerBindings { Start = "start", End = "end", Category = "kind" }
        : null;

    public override TimeSpan DefaultRange => TimeSpan.FromHours(24);

    public override TimeSpan MaxRange => TimeSpan.FromDays(14);

    public override int PointBudget => Budget;

    public override IEnumerable<(string Field, string Message)> Validate(StateSpansParameters parameters)
    {
        if (parameters.Kinds is { } kinds && kinds.Distinct().Count() != kinds.Count)
            yield return ("kinds", "A kind is named twice.");
    }

    /// <summary>The kinds read when none are named: the ones the dashboard chart draws.</summary>
    internal static readonly IReadOnlyList<ReportSpanKind> ChartKinds = [.. Enum.GetValues<ReportSpanKind>().Where(k => CategoryOf(k) is null)];

    /// <summary>The kinds asked for that the caller reads: a kind it may not read is not drawn, so it does not name the layer.</summary>
    public override string? LayerTitle(StateSpansParameters parameters, IReadOnlySet<string> granted) =>
        (parameters.Kinds is { Count: > 0 } asked ? asked : ChartKinds)
            .Where(k => Scope.Satisfies(granted, ScopeOf(k))).Select(Words).ToList() is { Count: > 0 } read
            ? string.Join(", ", read)
            : null;

    /// <summary>The scope each kind needs, as the chart's endpoint redacts it; an activity of sleep needs sleep.read in place of treatments.read.</summary>
    internal static string ScopeOf(ReportSpanKind kind) => kind switch
    {
        ReportSpanKind.PumpMode => Scope.DevicesRead,
        ReportSpanKind.Profile => Scope.TherapyRead,
        _ when CategoryOf(kind) is { } category => StateSpanReadScopeGuard.RequiredReadScope(category),
        _ => Scope.TreatmentsRead,
    };

    /// <summary>The state span category a kind the chart does not draw is read from; null for a kind the chart draws.</summary>
    internal static StateSpanCategory? CategoryOf(ReportSpanKind kind) => kind switch
    {
        ReportSpanKind.TemporaryTarget => StateSpanCategory.TemporaryTarget,
        ReportSpanKind.PumpConnectivity => StateSpanCategory.PumpConnectivity,
        ReportSpanKind.DataExclusion => StateSpanCategory.DataExclusion,
        ReportSpanKind.Motion => StateSpanCategory.Motion,
        _ => null,
    };

    /// <summary>The theme color of a span of a kind the chart does not draw, by its state.</summary>
    internal static ChartColor ColorOf(ReportSpanKind kind, string? state) => kind switch
    {
        ReportSpanKind.TemporaryTarget => ChartColor.Chart3,
        ReportSpanKind.PumpConnectivity => ConnectivityOf(state) switch
        {
            PumpConnectivityState.Connected => ChartColor.PumpModeAutomatic,
            PumpConnectivityState.Removed => ChartColor.PumpModeOff,
            PumpConnectivityState.BluetoothOff => ChartColor.SystemEventWarning,
            _ => ChartColor.PumpModeSuspended,
        },
        ReportSpanKind.Motion => ChartColor.Steps,
        _ => ChartColor.MutedForeground,
    };

    /// <summary>A stored pump-connectivity state in any case; null when it names no state.</summary>
    private static PumpConnectivityState? ConnectivityOf(string? state) =>
        EnumNames.TryParseDefined<PumpConnectivityState>(state, out var c) ? c : null;

    internal static string Words(ReportSpanKind kind) => kind switch
    {
        ReportSpanKind.PumpMode => "Pump mode",
        ReportSpanKind.Profile => "Profile",
        ReportSpanKind.Override => "Override",
        ReportSpanKind.Activity => "Activity",
        ReportSpanKind.TempBasal => "Temp basal",
        ReportSpanKind.TemporaryTarget => "Temporary target",
        ReportSpanKind.PumpConnectivity => "Pump connection",
        ReportSpanKind.DataExclusion => "Data left out",
        ReportSpanKind.Motion => "Motion",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The dataset a span is read from, as the read log names it.</summary>
    internal static string ReadOf(Span span) => span.Kind switch
    {
        ReportSpanKind.Activity when span.Sleep => ReportReadCategory.Sleep,
        ReportSpanKind.Activity or ReportSpanKind.TempBasal => ReportReadCategory.Treatments,
        ReportSpanKind.PumpMode => ReportReadCategory.Of(StateSpanCategory.PumpMode),
        ReportSpanKind.Profile => ReportReadCategory.Of(StateSpanCategory.Profile),
        ReportSpanKind.Override => ReportReadCategory.Of(StateSpanCategory.Override),
        ReportSpanKind.TemporaryTarget => ReportReadCategory.Of(StateSpanCategory.TemporaryTarget),
        ReportSpanKind.PumpConnectivity => ReportReadCategory.Of(StateSpanCategory.PumpConnectivity),
        ReportSpanKind.DataExclusion => ReportReadCategory.Of(StateSpanCategory.DataExclusion),
        ReportSpanKind.Motion => ReportReadCategory.Of(StateSpanCategory.Motion),
        _ => throw new ArgumentOutOfRangeException(nameof(span), span.Kind, null),
    };

    /// <summary>One span before it is a row.</summary>
    internal sealed record Span(ReportSpanKind Kind, string Label, long Start, long End, ChartColor Color, bool Sleep = false);

    public override async Task<ReportDatasetOutput> RunAsync(StateSpansParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var kinds = parameters.Kinds is { Count: > 0 } asked ? asked : ChartKinds;
        var from = request.From.ToUnixTimeMilliseconds();
        var to = request.To.ToUnixTimeMilliseconds();
        var withheld = kinds.Where(k => !request.HasScope(ScopeOf(k))).ToList();

        var spans = kinds.Any(k => CategoryOf(k) is null)
            ? Spans(await request.Cache.ChartAsync(request, cancellationToken), kinds, from, to)
            : [];
        var stored = kinds.Where(k => CategoryOf(k) is not null && !withheld.Contains(k)).ToList();
        if (stored.Count > 0)
        {
            var read = await request.Services.GetRequiredService<IStateSpanService>().GetStateSpansInCategoriesAsync(
                [.. stored.Select(k => CategoryOf(k)!.Value)], null, request.From.UtcDateTime, request.To.UtcDateTime, null, null,
                TreatmentsDataset.RecordLimit, 0, false, cancellationToken);
            spans.AddRange(Stored(read, stored, from, to));
            spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        var kept = spans.OrderBy(s => s.Start).Take(Budget).ToList();
        foreach (var (dataset, count) in kept.GroupBy(ReadOf).Select(g => (g.Key, g.Count())))
            request.ReadLog.Record(dataset, count);
        var rows = kept.Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["kind"] = Words(s.Kind),
            ["label"] = s.Label,
            ["start"] = s.Start,
            ["end"] = s.End,
            ["color"] = EnumWireNames<ChartColor>.Of(s.Color),
        }).ToList();

        var counts = kinds.Where(k => !withheld.Contains(k))
            .Select(k => (Kind: k, Count: spans.Count(s => s.Kind == k)))
            .ToList();
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"State spans from {ReportFacts.Window(request.From, request.To, request.Clock)}."),
        };
        lines.AddRange(counts.Select(c => $"{Words(c.Kind)}: {ReportFacts.Plural(c.Count, "span")}."));
        if (withheld.Count > 0)
            lines.Add($"Not shown, because the token does not hold the scope they need: {string.Join(", ", withheld.Select(Words))}.");
        if (kept.Count < spans.Count)
            lines.Add($"The rows hold the first {kept.Count} of {spans.Count} spans.");

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = string.Join('\n', lines),
            Facts = [.. counts.Select(c => ReportFacts.Count(Words(c.Kind), c.Count, "spans").Of("start", "end"))],
            Sentence = spans.Count == 0 ? "No state spans in this period." : $"{ReportFacts.Plural(spans.Count, "span")} in this period.",
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(spans.Count, "span")}.",
            Resolution = new ReportResolution(0, 0, spans.Count, kept.Count, kept.Count < spans.Count),
        };
    }

    /// <summary>The redacted payload's spans of <paramref name="kinds"/>, each cut to the range; one still running ends at the range's end
    /// or after its <see cref="StateSpanLongestRun"/>, whichever is first.</summary>
    internal static List<Span> Spans(DashboardChartData data, IReadOnlyCollection<ReportSpanKind> kinds, long from, long to)
    {
        var spans = new List<Span>();
        void Add(ReportSpanKind kind, IEnumerable<ChartStateSpanDto> source)
        {
            if (!kinds.Contains(kind))
                return;
            foreach (var s in source)
            {
                var start = Math.Max(s.StartMills, from);
                var ended = s.Category is { } category
                    ? StateSpanLongestRun.LatestEndMills(category, s.StartMills, s.EndMills)
                    : s.EndMills;
                var end = Math.Min(ended ?? to, to);
                if (end > start)
                    spans.Add(new Span(kind, string.IsNullOrWhiteSpace(s.State) ? Words(kind) : s.State, start, end, s.Color, s.Kind == ChartSpanKind.Sleep));
            }
        }
        Add(ReportSpanKind.PumpMode, data.PumpModeSpans.Where(s => s.Category != StateSpanCategory.LoopSuspension));
        Add(ReportSpanKind.Profile, data.ProfileSpans);
        Add(ReportSpanKind.Override, data.OverrideSpans);
        Add(ReportSpanKind.Activity, data.ActivitySpans);
        Add(ReportSpanKind.TempBasal, data.TempBasalSpans);
        return spans;
    }

    /// <summary>
    /// The stored spans of <paramref name="kinds"/> (kinds the chart does not draw), each cut to the range as
    /// <see cref="Spans"/> cuts them. A temporary target ends as <see cref="TemporaryTargetRuns"/> says, and one
    /// with no end after its <see cref="StateSpanLongestRun"/>.
    /// </summary>
    internal static IEnumerable<Span> Stored(IEnumerable<StateSpan> read, IReadOnlyCollection<ReportSpanKind> kinds, long from, long to)
    {
        var spans = read.ToList();
        var targetEnds = new Dictionary<StateSpan, long?>(ReferenceEqualityComparer.Instance);
        foreach (var (target, ranTo) in TemporaryTargetRuns.Of(spans))
            targetEnds[target] = ranTo;
        foreach (var s in spans)
        {
            var matched = kinds.Where(k => CategoryOf(k) == s.Category).ToList();
            if (matched.Count == 0)
                continue;
            var kind = matched[0];
            var ended = s.LatestEndMills;
            if (kind == ReportSpanKind.TemporaryTarget && !targetEnds.TryGetValue(s, out ended))
                continue;
            var start = Math.Max(s.StartMills, from);
            var end = Math.Min(ended ?? to, to);
            if (end > start)
                yield return new Span(kind, StoredLabel(kind, s.State), start, end, ColorOf(kind, s.State));
        }
    }

    /// <summary>A stored span's name: its state in words, or the kind where it has none.</summary>
    private static string StoredLabel(ReportSpanKind kind, string? state) => (kind, state) switch
    {
        (_, null or "") => Words(kind),
        (ReportSpanKind.PumpConnectivity, _) when ConnectivityOf(state) is PumpConnectivityState.BluetoothOff => "Bluetooth off",
        (ReportSpanKind.TemporaryTarget, _) when TemporaryTargetStates.Of(state) is TemporaryTargetState.Active => "Temporary target",
        _ => state,
    };
}
