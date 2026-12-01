using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// A kind of treatment record the <c>treatments</c> dataset reads: the Treatment Log's kinds that are
/// treatments (<see cref="Nocturne.Core.Models.TreatmentLogCategory"/>, without device events), the temp
/// basals and overrides the dashboard chart draws, and BG checks, which are glucose and need glucose.read.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportTreatmentType>))]
internal enum ReportTreatmentType
{
    [EnumMember(Value = "bolus"), JsonStringEnumMemberName("bolus")]
    Bolus,

    [EnumMember(Value = "carbs"), JsonStringEnumMemberName("carbs")]
    Carbs,

    [EnumMember(Value = "temp_basal"), JsonStringEnumMemberName("temp_basal")]
    TempBasal,

    [EnumMember(Value = "note"), JsonStringEnumMemberName("note")]
    Note,

    [EnumMember(Value = "override"), JsonStringEnumMemberName("override")]
    Override,

    [EnumMember(Value = "basal_injection"), JsonStringEnumMemberName("basal_injection")]
    BasalInjection,

    [EnumMember(Value = "bg_check"), JsonStringEnumMemberName("bg_check")]
    BgCheck,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TreatmentsParameters : ReportDatasetParameters
{
    public const string Name = "treatments";

    [Description("The kinds to read: bolus, carbs, temp_basal, note, override, basal_injection, bg_check. Optional; default every kind.")]
    public IReadOnlyList<ReportTreatmentType>? Types { get; init; }

    [Description("Keep only carb entries of at least this many grams. Optional; the other kinds are not affected.")]
    [Range(0, 1000)]
    [DisplayName("Smallest carb entry (g)")]
    public double? MinCarbs { get; init; }

    [Description("Keep only boluses and long-acting injections of at least this many units. Optional; the other kinds are not affected.")]
    [Range(0, 100)]
    [DisplayName("Smallest insulin dose (U)")]
    public double? MinInsulin { get; init; }
}

/// <summary>
/// The treatment records in the range, one row each, read from the repositories the Treatment Log
/// reads (<c>TreatmentLogController</c>) and, for temp basals and overrides, the ones the dashboard
/// chart draws them from. Every kind is a treatments.read category.
/// </summary>
internal sealed class TreatmentsDataset : ReportDataset<TreatmentsParameters>
{
    /// <summary>The most rows a panel carries; a range with more keeps its latest and says so.</summary>
    public const int Budget = 500;

    /// <summary>The most records read per kind: the Treatment Log's limit.</summary>
    internal const int RecordLimit = Controllers.V4.Analytics.TreatmentLogController.RecordLimit;

    internal const int MaxDetailLength = 120;

    public override string Label => "Treatments";

    public override string Description => "Boluses, carbs, temp basals, notes, overrides, long-acting injections and BG checks.";

    public override string RequiredScope => Scope.TreatmentsRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the record starts, Unix milliseconds."),
        new("type", "Type", ReportFieldKind.Category, null, "bolus, carbs, temp_basal, note, override, basal_injection or bg_check."),
        new("insulin", "Bolus", ReportFieldKind.Number, "U", "Units of a bolus. Empty for every other kind.",
            Color: ChartColor.InsulinBolus, Marker: ReportMarkerKind.Bolus, Aggregate: ReportAggregate.Sum),
        new("injectionUnits", "Injection", ReportFieldKind.Number, "U", "Units of a long-acting injection. Empty for every other kind.",
            Color: ChartColor.InsulinBasal, Marker: ReportMarkerKind.BasalInjection, Aggregate: ReportAggregate.Sum),
        new("carbs", "Carbs", ReportFieldKind.Number, "g", "Grams of a carb entry.", Color: ChartColor.Carbs, Marker: ReportMarkerKind.Carbs,
            Aggregate: ReportAggregate.Sum),
        new("bgCheck", "BG check", ReportFieldKind.Number, ReportField.GlucoseUnit, "A finger-stick reading. Empty for every other kind.",
            Scope.GlucoseRead, ChartColor.GlucoseInRange, Marker: ReportMarkerKind.BgCheck, Aggregate: ReportAggregate.Mean),
        new("rate", "Rate", ReportFieldKind.Number, "U/h", "The rate of a temp basal.", Aggregate: ReportAggregate.Last),
        new("durationMinutes", "Duration", ReportFieldKind.Number, "min", "How long a temp basal or override ran. Empty while it runs.",
            Aggregate: ReportAggregate.Max),
        new(ReportField.AutomaticField, "Automatic", ReportFieldKind.Category, null, "'yes' for a bolus the algorithm gave."),
        new("detail", "Detail", ReportFieldKind.Category, null,
            "The bolus type, the temp basal's origin, the override's name, the insulin of an injection, or a note's text (cut to 120 characters)."),
    ];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Markers => new ReportLayerBindings { X = "time", Y = ["insulin", "injectionUnits", "carbs", "bgCheck"] },
        ReportMark.Points or ReportMark.Bars => new ReportLayerBindings { X = "time", Y = ["insulin"] },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Markers, ReportMark.Points, ReportMark.Bars];

    public override TimeSpan DefaultRange => TimeSpan.FromHours(24);

    public override TimeSpan MaxRange => TimeSpan.FromDays(14);

    public override int PointBudget => Budget;

    public override IEnumerable<(string Field, string Message)> Validate(TreatmentsParameters p)
    {
        if (p.Types is { Count: 0 })
            yield return ("types", "Pick at least one kind, or none for every kind.");
        if (p.MinCarbs is < 0 or > 1000)
            yield return ("minCarbs", "Send 0 to 1000 grams.");
        if (p.MinInsulin is < 0 or > 100)
            yield return ("minInsulin", "Send 0 to 100 units.");
    }

    /// <summary>One record as a row, before the fields are picked.</summary>
    internal sealed record Record(
        long Time,
        ReportTreatmentType Type,
        double? Insulin = null,
        double? Carbs = null,
        double? Rate = null,
        double? DurationMinutes = null,
        bool? Automatic = null,
        string? Detail = null,
        double? GlucoseMgdl = null);

    /// <summary>The kinds of record each field carries a value of; a chart layer reads only the kinds of the fields it draws.</summary>
    private static readonly IReadOnlyDictionary<string, ReportTreatmentType[]> KindsOfField = new Dictionary<string, ReportTreatmentType[]>
    {
        ["insulin"] = [ReportTreatmentType.Bolus],
        ["injectionUnits"] = [ReportTreatmentType.BasalInjection],
        ["carbs"] = [ReportTreatmentType.Carbs],
        ["bgCheck"] = [ReportTreatmentType.BgCheck],
        ["rate"] = [ReportTreatmentType.TempBasal],
        ["durationMinutes"] = [ReportTreatmentType.TempBasal, ReportTreatmentType.Override],
    };

    /// <summary>The kinds a chart layer drawing <paramref name="fields"/> reads: those of its fields, or every kind asked for when its fields name none.</summary>
    internal static IReadOnlySet<ReportTreatmentType> KindsFor(IReadOnlySet<ReportTreatmentType> asked, IReadOnlyList<string>? fields)
    {
        var drawn = (fields ?? []).SelectMany(f => KindsOfField.GetValueOrDefault(f) ?? []).ToHashSet();
        return drawn.Count == 0 ? asked : asked.Where(drawn.Contains).ToHashSet();
    }

    public override string? ReadVariant(ReportReadShape shape)
    {
        var drawn = (shape.Fields ?? []).Where(KindsOfField.ContainsKey).Order(StringComparer.Ordinal).ToList();
        return drawn.Count == 0 && !shape.Whole ? null : $"{string.Join(',', drawn)}{(shape.Whole ? "|whole" : "")}";
    }

    public override async Task<ReportDatasetOutput> RunAsync(TreatmentsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var kinds = request.Kind == ReportPanelKind.Chart ? KindsFor(Kinds(parameters), request.Fields) : Kinds(parameters);
        var glucose = request.HasScope(Scope.GlucoseRead);
        IReadOnlySet<ReportTreatmentType> read = glucose ? kinds : kinds.Where(k => k != ReportTreatmentType.BgCheck).ToHashSet();
        var (records, limited) = await ReadAsync(request.Services, read, request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken);
        var kept = Filter(records, parameters);
        var treatments = records.Count(r => r.Type != ReportTreatmentType.BgCheck);
        if (treatments > 0)
            request.ReadLog.Record(ReportReadCategory.Treatments, treatments);
        if (records.Count > treatments)
            request.ReadLog.Record(ReportReadCategory.Glucose, records.Count - treatments);
        IReadOnlyList<ReportOmittedField> omitted = !glucose && kinds.Contains(ReportTreatmentType.BgCheck)
            ? [new ReportOmittedField("bgCheck", Scope.GlucoseRead)]
            : [];

        var latest = request.Whole ? kept.OrderBy(r => r.Time).ToList() : kept.OrderByDescending(r => r.Time).Take(Budget).OrderBy(r => r.Time).ToList();
        var summary = Summarise(kept, request.From, request.To, read,
            request.Services.GetRequiredService<IStatisticsService>(), latest.Count, limited, request.Clock);
        var budgetCut = latest.Count < kept.Count;
        var limitCut = records.Where(r => limited.Contains(r.Type)).Select(r => (long?)r.Time).Min();
        long? completeFrom = budgetCut ? Math.Max(latest[0].Time, limitCut ?? long.MinValue) : limitCut;
        string? cutNote = completeFrom is { } cutAt
            ? budgetCut
                ? $"Only the latest {latest.Count} of {kept.Count} records are shown, from {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(cutAt), request.Clock)}."
                : $"The read stopped at {RecordLimit} records of a kind, so the records start at {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(cutAt), request.Clock)}."
            : null;

        return new ReportDatasetOutput
        {
            Rows = [.. latest.Select(r => Row(r, request.UseMmol))],
            Summary = summary,
            Facts = FactsOf(kept, read),
            Omitted = omitted,
            Sentence = kept.Count == 0
                ? "No treatment records of these kinds in this period."
                : latest.Count < kept.Count
                    ? $"The table holds the latest {latest.Count} of {kept.Count} records; the counts cover all of them."
                    : $"The table holds every record, newest last.",
            SentenceAbout = kept.Count == 0 ? null : [],
            CompleteFrom = completeFrom,
            CutNote = cutNote,
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(kept.Count, "record")}.",
            Resolution = new ReportResolution(0, 0, kept.Count, latest.Count, latest.Count < kept.Count),
        };
    }

    /// <summary>The kinds a request names, every kind when it names none.</summary>
    internal static IReadOnlySet<ReportTreatmentType> Kinds(TreatmentsParameters parameters) =>
        (parameters.Types is { Count: > 0 } types ? types : Enum.GetValues<ReportTreatmentType>()).ToHashSet();

    /// <summary>The records of <paramref name="kinds"/> from <paramref name="from"/> to <paramref name="to"/>, as rows before filtering.</summary>
    /// <returns>The rows, and the kinds whose read stopped at <see cref="RecordLimit"/>, so their counts are of the latest records only.</returns>
    internal static async Task<(List<Record> Rows, IReadOnlySet<ReportTreatmentType> Limited)> ReadAsync(
        IServiceProvider services, IReadOnlySet<ReportTreatmentType> kinds, DateTime from, DateTime to, CancellationToken ct)
    {
        var rows = new List<Record>();
        if (kinds.Contains(ReportTreatmentType.Bolus))
            rows.AddRange((await services.GetRequiredService<IBolusRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct))
                .Select(b => new Record(b.Mills, ReportTreatmentType.Bolus, Insulin: b.Insulin, Automatic: b.Automatic, Detail: b.BolusType?.ToString())));
        if (kinds.Contains(ReportTreatmentType.Carbs))
            rows.AddRange((await services.GetRequiredService<ICarbIntakeRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct))
                .Select(c => new Record(c.Mills, ReportTreatmentType.Carbs, Carbs: c.Carbs)));
        if (kinds.Contains(ReportTreatmentType.TempBasal))
            rows.AddRange((await services.GetRequiredService<ITempBasalRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct))
                .Select(t => new Record(t.StartMills, ReportTreatmentType.TempBasal, Rate: t.Rate, DurationMinutes: Minutes(t.StartTimestamp, t.EndTimestamp),
                    Detail: t.Origin.ToString())));
        if (kinds.Contains(ReportTreatmentType.Note))
            rows.AddRange((await services.GetRequiredService<INoteRepository>().GetAsync(from, to, null, null, RecordLimit, ct: ct))
                .Select(n => new Record(n.Mills, ReportTreatmentType.Note, Detail: Cut(n.Text))));
        if (kinds.Contains(ReportTreatmentType.Override))
            rows.AddRange((await services.GetRequiredService<IStateSpanService>().GetStateSpansInCategoriesAsync(
                    [StateSpanCategory.Override], null, from, to, null, null, RecordLimit, 0, true, ct))
                .Select(s => new Record(s.StartMills, ReportTreatmentType.Override, DurationMinutes: Minutes(s.StartTimestamp, s.EndTimestamp),
                    Detail: Cut(s.State))));
        if (kinds.Contains(ReportTreatmentType.BasalInjection))
            rows.AddRange((await services.GetRequiredService<IBasalInjectionRepository>().GetAsync(from, to, null, null, RecordLimit, 0, true, ct))
                .Select(i => new Record(i.Mills, ReportTreatmentType.BasalInjection, Insulin: i.Units, Detail: Cut(i.InsulinContext?.InsulinName))));
        if (kinds.Contains(ReportTreatmentType.BgCheck))
            rows.AddRange((await services.GetRequiredService<IBGCheckRepository>().GetAsync(from, to, null, null, RecordLimit, 0, true, ct))
                .Select(b => new Record(b.Mills, ReportTreatmentType.BgCheck, GlucoseMgdl: b.Mgdl, Detail: b.GlucoseType?.ToString())));
        var limited = rows.GroupBy(r => r.Type).Where(g => g.Count() >= RecordLimit).Select(g => g.Key).ToHashSet();
        return (rows, limited);
    }

    /// <summary>The records the amount filters keep: each applies to its own kinds only.</summary>
    internal static List<Record> Filter(IEnumerable<Record> records, TreatmentsParameters parameters) =>
        [.. records.Where(r => r.Type switch
        {
            ReportTreatmentType.Carbs => parameters.MinCarbs is not { } min || r.Carbs >= min,
            ReportTreatmentType.Bolus or ReportTreatmentType.BasalInjection => parameters.MinInsulin is not { } min || r.Insulin >= min,
            _ => true,
        }).OrderBy(r => r.Time)];

    internal static IReadOnlyDictionary<string, object?> Row(Record r, bool useMmol) => new Dictionary<string, object?>
    {
        ["time"] = r.Time,
        ["type"] = Wire(r.Type),
        ["insulin"] = r.Type == ReportTreatmentType.Bolus && r.Insulin is { } u ? ScaledRounding.Round(u, 2) : null,
        ["injectionUnits"] = r.Type == ReportTreatmentType.BasalInjection && r.Insulin is { } units ? ScaledRounding.Round(units, 2) : null,
        ["carbs"] = r.Carbs is { } g ? ScaledRounding.Round(g, 1) : null,
        ["bgCheck"] = r.GlucoseMgdl is { } mgdl ? ReportGlucose.Scale(mgdl, useMmol) : null,
        ["rate"] = r.Rate is { } rate ? ScaledRounding.Round(rate, 3) : null,
        ["durationMinutes"] = r.DurationMinutes is { } m ? Math.Round(m) : null,
        ["automatic"] = r.Automatic switch { true => "yes", false => "no", null => null },
        ["detail"] = r.Detail,
    };

    internal static string Wire(ReportTreatmentType type) => type switch
    {
        ReportTreatmentType.Bolus => "bolus",
        ReportTreatmentType.Carbs => "carbs",
        ReportTreatmentType.TempBasal => "temp_basal",
        ReportTreatmentType.Note => "note",
        ReportTreatmentType.Override => "override",
        ReportTreatmentType.BasalInjection => "basal_injection",
        ReportTreatmentType.BgCheck => "bg_check",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static double? Minutes(DateTime start, DateTime? end) => end is { } e ? (e - start).TotalMinutes : null;

    private static string? Cut(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : text.Trim() is var t && t.Length > MaxDetailLength ? t[..MaxDetailLength] + "..." : text.Trim();

    /// <summary>Each kind asked for, counted, with the insulin or carbs in all as the note.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<Record> records, IReadOnlySet<ReportTreatmentType> kinds)
    {
        var facts = new List<ReportFact>();
        void Add(ReportTreatmentType type, string label, string[] about, Func<IReadOnlyList<Record>, string?>? note = null)
        {
            if (!kinds.Contains(type))
                return;
            var of = records.Where(r => r.Type == type).ToList();
            facts.Add(ReportFacts.Count(label, of.Count, null, of.Count > 0 ? note?.Invoke(of) : null).Of(about));
        }
        Add(ReportTreatmentType.Bolus, "Boluses", ["insulin"], of => $"{ReportFacts.Number(of.Sum(r => r.Insulin ?? 0), "0.##")} U in all");
        Add(ReportTreatmentType.Carbs, "Carb entries", ["carbs"], of => $"{ReportFacts.Number(of.Sum(r => r.Carbs ?? 0), "0")} g in all");
        Add(ReportTreatmentType.TempBasal, "Temp basals", ["rate"]);
        Add(ReportTreatmentType.Override, "Overrides", ["durationMinutes"]);
        Add(ReportTreatmentType.Note, "Notes", ["detail"]);
        Add(ReportTreatmentType.BasalInjection, "Injections", ["injectionUnits"], of => $"{ReportFacts.Number(of.Sum(r => r.Insulin ?? 0), "0.##")} U in all");
        Add(ReportTreatmentType.BgCheck, "BG checks", ["bgCheck"]);
        return facts;
    }

    /// <summary>
    /// Counts and totals per kind, the largest bolus and carb entry, the latest of each: never the rows
    /// themselves, so the text stays short however many records the range holds.
    /// </summary>
    internal static string Summarise(
        IReadOnlyList<Record> records,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<ReportTreatmentType> kinds,
        IStatisticsService statistics,
        int rowsServed,
        IReadOnlySet<ReportTreatmentType>? limited = null,
        ReportClock? clock = null)
    {
        string At(long mills) => (clock ?? ReportClock.Utc).DateTime(DateTimeOffset.FromUnixTimeMilliseconds(mills));
        static string N(double value, string format = "0.##") => value.ToString(format, CultureInfo.InvariantCulture);

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Treatments from {ReportFacts.Window(from, to, clock)}.").Append('\n');
        if (records.Count == 0)
            return text.Append("No treatment records of these kinds in this period.").ToString();

        var boluses = records.Where(r => r.Type == ReportTreatmentType.Bolus).ToList();
        var carbs = records.Where(r => r.Type == ReportTreatmentType.Carbs).ToList();
        var summary = statistics.CalculateTreatmentSummary(
            boluses.Select(b => new Core.Models.V4.Bolus { Insulin = b.Insulin ?? 0, Automatic = b.Automatic ?? false }),
            carbs.Select(c => new Core.Models.V4.CarbIntake { Carbs = c.Carbs ?? 0 }));

        if (kinds.Contains(ReportTreatmentType.Bolus))
        {
            text.Append(CultureInfo.InvariantCulture, $"Boluses: {boluses.Count}");
            if (boluses.Count > 0)
            {
                var automatic = boluses.Where(b => b.Automatic == true).ToList();
                var largest = boluses.MaxBy(b => b.Insulin)!;
                text.Append(CultureInfo.InvariantCulture, $", {N(summary.Totals.Insulin.Bolus)} U in all");
                if (automatic.Count > 0)
                    text.Append(CultureInfo.InvariantCulture, $" ({automatic.Count} given by the algorithm)");
                text.Append(CultureInfo.InvariantCulture, $". Largest {N(largest.Insulin!.Value)} U at {At(largest.Time)}. Latest {N(boluses[^1].Insulin!.Value)} U at {At(boluses[^1].Time)}");
            }
            text.Append(".\n");
        }

        if (kinds.Contains(ReportTreatmentType.Carbs))
        {
            text.Append(CultureInfo.InvariantCulture, $"Carb entries: {carbs.Count}");
            if (carbs.Count > 0)
            {
                var largest = carbs.MaxBy(c => c.Carbs)!;
                text.Append(CultureInfo.InvariantCulture, $", {N(summary.Totals.Food.Carbs, "0")} g in all. Largest {N(largest.Carbs!.Value, "0")} g at {At(largest.Time)}. "
                    + $"Latest {N(carbs[^1].Carbs!.Value, "0")} g at {At(carbs[^1].Time)}");
            }
            text.Append(".\n");
        }

        void CountOf(ReportTreatmentType type, string words)
        {
            if (!kinds.Contains(type))
                return;
            var of = records.Where(r => r.Type == type).ToList();
            text.Append(CultureInfo.InvariantCulture, $"{words}: {of.Count}");
            if (of.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $". Latest at {At(of[^1].Time)}");
            text.Append(".\n");
        }

        CountOf(ReportTreatmentType.TempBasal, "Temp basals");
        CountOf(ReportTreatmentType.Override, "Overrides");
        CountOf(ReportTreatmentType.Note, "Notes");
        CountOf(ReportTreatmentType.BgCheck, "BG checks");
        if (kinds.Contains(ReportTreatmentType.BasalInjection))
        {
            var injections = records.Where(r => r.Type == ReportTreatmentType.BasalInjection).ToList();
            text.Append(CultureInfo.InvariantCulture, $"Long-acting injections: {injections.Count}");
            if (injections.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $". Latest {N(injections[^1].Insulin ?? 0)} U at {At(injections[^1].Time)}");
            text.Append(".\n");
        }

        if (limited is { Count: > 0 })
            text.Append(CultureInfo.InvariantCulture,
                $"Only the latest {RecordLimit} records of each kind are read, and this period has more of these kinds: "
                + $"{string.Join(", ", limited.Order().Select(Wire))}. Their counts and totals cover only those records.\n");
        if (rowsServed < records.Count)
            text.Append(CultureInfo.InvariantCulture,
                $"The rows hold the latest {rowsServed} of {records.Count} records. The counts above cover all {records.Count} records.\n");
        return text.ToString().TrimEnd();
    }
}
