using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;
using Nocturne.API.Reports.Derived;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using MvcJsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Reports;

/// <summary>What the report builder may compose: the limits of a spec, every dataset, mark and derived op, and the workspace vocabulary.</summary>
/// <param name="MaxPanels">The most panels one report holds.</param>
/// <param name="MaxTracks">The most tracks one chart holds.</param>
/// <param name="MaxLayers">The most layers one chart holds.</param>
/// <param name="MaxUnitsPerTrack">The most units one track's layers on an axis may be in: a left and a right axis.</param>
/// <param name="MaxReads">The most dataset reads one report makes, a derived layer's sources counted; one query read twice counts once.</param>
/// <param name="MaxTitleLength">The longest report, panel, track or layer title.</param>
/// <param name="MaxRangeHours">The longest range any dataset covers, in hours.</param>
/// <param name="MaxNameLength">The longest name a saved report may have.</param>
/// <param name="MaxGridMinutes">The coarsest grid a chart may give, in minutes.</param>
/// <param name="PanelKinds">Every kind of panel a report may hold.</param>
/// <param name="Marks">Every mark a chart layer may be drawn as.</param>
/// <param name="Ops">Every series the API can derive from the datasets.</param>
/// <param name="Datasets">Every dataset, one the caller may not read included and marked so.</param>
/// <param name="Workspace">The signals and settings the report workspace offers.</param>
/// <param name="FlagFacts">The dataset fields a flag rule may judge, in dataset order.</param>
public sealed record CustomReportCatalogue(
    [property: Required] int MaxPanels,
    [property: Required] int MaxTracks,
    [property: Required] int MaxLayers,
    [property: Required] int MaxUnitsPerTrack,
    [property: Required] int MaxReads,
    [property: Required] int MaxTitleLength,
    [property: Required] int MaxRangeHours,
    [property: Required] int MaxNameLength,
    [property: Required] int MaxGridMinutes,
    [property: Required] IReadOnlyList<CustomReportPanelKind> PanelKinds,
    [property: Required] IReadOnlyList<CustomReportMark> Marks,
    [property: Required] IReadOnlyList<CustomReportOp> Ops,
    [property: Required] IReadOnlyList<CustomReportDataset> Datasets,
    [property: Required] CustomReportWorkspace Workspace,
    [property: Required] IReadOnlyList<CustomReportFlagFact> FlagFacts);

/// <summary>A dataset field a flag rule may judge: one number per person, over a range or as it is now.</summary>
/// <param name="Dataset">The name a condition gives the dataset.</param>
/// <param name="Field">The field. A glucose field is in mg/dL, the unit a rule's value is always in.</param>
/// <param name="Kind">period: over the last N days, kept for up to 15 minutes; live: as it is now, read every time, with no range.</param>
/// <param name="Range">
/// For a glucose time figure, the target range it is measured against: consensus (one range for everyone) or own (each
/// person's own target range, whose bound the judgement states). Null for any other fact.
/// </param>
/// <param name="Scopes">Every scope a caller needs to judge it for a person: the dataset's, the field's own, and reports.read for a period fact.</param>
/// <param name="MaxDays">The longest range a condition on it takes, in days; null for a live fact.</param>
/// <param name="Glucose">
/// What the fact measures in glucose. A level is held in mg/dL and a rate in mg/dL per minute, as the field's unit says,
/// and a reader sees both in their own unit.
/// </param>
/// <param name="Band">For a time-in-band figure, the band whose share of the time it is, with its edges; null for any other fact.</param>
public sealed record CustomReportFlagFact(
    [property: Required] string Dataset,
    [property: Required] CustomReportField Field,
    [property: Required] string Kind,
    string? Range,
    [property: Required] IReadOnlyList<string> Scopes,
    int? MaxDays,
    [property: Required] FlagFactGlucose Glucose,
    CustomReportFlagFactBand? Band = null);

/// <summary>
/// The glucose band a time figure is the share of the time of, as a short form of the fact: its kind, and the edges the
/// figure is measured against.
/// </summary>
/// <param name="Kind">Which band.</param>
/// <param name="FromMgdl">
/// The band's low edge in mg/dL. Null when the band has none, and for a band of a person's consensus target range
/// (which follows their target group) or own range, whose edges differ per person.
/// </param>
/// <param name="ToMgdl">The band's high edge in mg/dL, null as <paramref name="FromMgdl"/> is.</param>
public sealed record CustomReportFlagFactBand(
    [property: Required] FlagFactBandKind Kind,
    double? FromMgdl,
    double? ToMgdl);

/// <summary>A kind of panel, with its words.</summary>
public sealed record CustomReportPanelKind([property: Required] string Name, [property: Required] string Label);

/// <summary>A mark a layer is drawn as.</summary>
/// <param name="Name">The name a spec gives it.</param>
/// <param name="Label">Its name in words.</param>
/// <param name="HasAxis">Whether it draws on a vertical axis; markers and spans do not.</param>
/// <param name="XKinds">The horizontal axes it may lie along.</param>
/// <param name="Slots">Its bindings and the field kinds each accepts.</param>
public sealed record CustomReportMark(
    [property: Required] string Name,
    [property: Required] string Label,
    [property: Required] bool HasAxis,
    [property: Required] IReadOnlyList<string> XKinds,
    [property: Required] IReadOnlyList<CustomReportMarkSlot> Slots);

/// <summary>One binding of a mark.</summary>
/// <param name="Key">The name of the binding in a layer's bindings.</param>
/// <param name="Label">What the binding is, in words.</param>
/// <param name="Input">field (one field), fields (an ordered list), boolean or choice.</param>
/// <param name="Accepts">The field kinds it takes (time, number, ...), or "marker" for a field with a treatment marker.</param>
/// <param name="Counts">For a list: the numbers of fields it takes; empty for any number from one.</param>
/// <param name="Required">Whether a layer must give it.</param>
public sealed record CustomReportMarkSlot(
    [property: Required] string Key,
    [property: Required] string Label,
    [property: Required] string Input,
    [property: Required] IReadOnlyList<string> Accepts,
    [property: Required] IReadOnlyList<int> Counts,
    [property: Required] bool Required);

/// <summary>A series the API derives from one or two sources.</summary>
/// <param name="Name">The name a spec gives the op.</param>
/// <param name="Label">Its name in words.</param>
/// <param name="Description">What it computes, in words.</param>
/// <param name="Sources">1 or 2.</param>
/// <param name="Parameters">Its settings beside its sources, as JSON Schema.</param>
/// <param name="XRule">The axis the series lies along, in words.</param>
/// <param name="UnitRule">The series' unit, in words.</param>
/// <param name="SourceXKinds">The axes a source may lie along.</param>
/// <param name="OutputXKinds">The axis a layer of it lies along for a source along each of <paramref name="SourceXKinds"/>, in the same order.</param>
/// <param name="SourceFieldKinds">The kinds of field a source may use; the field must also have an aggregate.</param>
/// <param name="Marks">The marks that may draw it, the default first, each with its bindings.</param>
public sealed record CustomReportOp(
    [property: Required] string Name,
    [property: Required] string Label,
    [property: Required] string Description,
    [property: Required] int Sources,
    [property: Required] JsonElement Parameters,
    [property: Required] string XRule,
    [property: Required] string UnitRule,
    [property: Required] IReadOnlyList<string> SourceXKinds,
    [property: Required] IReadOnlyList<string> OutputXKinds,
    [property: Required] IReadOnlyList<string> SourceFieldKinds,
    [property: Required] IReadOnlyList<CustomReportOpMark> Marks);

/// <summary>A mark that may draw a derived series, with the bindings it starts with.</summary>
public sealed record CustomReportOpMark([property: Required] string Name, [property: Required] CustomReportLayerBindings DefaultBindings);

/// <summary>A dataset a panel or a layer may read.</summary>
/// <param name="Name">The name a spec gives it.</param>
/// <param name="Label">Its name in words.</param>
/// <param name="Description">One line that says what it holds.</param>
/// <param name="RequiredScope">The read scope without which it is not read at all.</param>
/// <param name="Permitted">Whether the caller holds <paramref name="RequiredScope"/>.</param>
/// <param name="Parameters">Its parameters as JSON Schema (<see cref="ReportParametersSchema"/>).</param>
/// <param name="Fields">Every field of its rows, in the tenant's glucose unit.</param>
/// <param name="XKinds">The horizontal axes its layers may lie along.</param>
/// <param name="PanelKinds">
/// The kinds of panel other than a chart that may show it, each with the fields a panel of it shows when it names none.
/// </param>
/// <param name="Marks">The marks a chart layer of it may be drawn as, the default first, with their bindings.</param>
/// <param name="DefaultRangeHours">The range a panel gets when neither it nor the report gives one.</param>
/// <param name="MaxRangeHours">The longest range one read of it covers, in hours.</param>
/// <param name="RangeLimit">That limit as a sentence.</param>
/// <param name="MaxReadsPerReport">The most reads of it one report makes.</param>
/// <param name="SeriesField">
/// The field naming the group a row is in, for a dataset whose rows come in groups (the event groups of
/// event_response); a derived source of it names the group it reads. Null for a dataset in one group.
/// </param>
/// <param name="SeriesParameter">The parameter that lists the groups, one item each, for a dataset with <paramref name="SeriesField"/>.</param>
/// <param name="DefaultSeriesCount">The groups a query of it that lists none comes in (every meal: 1); null for a dataset in one group.</param>
public sealed record CustomReportDataset(
    [property: Required] string Name,
    [property: Required] string Label,
    [property: Required] string Description,
    [property: Required] string RequiredScope,
    [property: Required] bool Permitted,
    [property: Required] JsonElement Parameters,
    [property: Required] IReadOnlyList<CustomReportField> Fields,
    [property: Required] IReadOnlyList<string> XKinds,
    [property: Required] IReadOnlyList<CustomReportDatasetPanelKind> PanelKinds,
    [property: Required] IReadOnlyList<CustomReportDatasetMark> Marks,
    [property: Required] double DefaultRangeHours,
    [property: Required] double MaxRangeHours,
    [property: Required] string RangeLimit,
    [property: Required] int MaxReadsPerReport,
    string? SeriesField,
    string? SeriesParameter,
    int? DefaultSeriesCount);

/// <summary>A field of a dataset's rows.</summary>
/// <param name="Name">The name a binding or a column gives it.</param>
/// <param name="Label">Its name in words.</param>
/// <param name="Kind">time, number, category, percent, offset (minutes from an event), time_of_day or day.</param>
/// <param name="Unit">The unit of its values; null for a field without one.</param>
/// <param name="Description">What it holds, in words.</param>
/// <param name="Scope">The read scope it needs beyond the dataset's, or null.</param>
/// <param name="Permitted">Whether the caller holds the dataset's scope and <paramref name="Scope"/>.</param>
/// <param name="Aggregate">How it folds onto a chart's grid: sum, last, mean or max; null when it cannot be folded.</param>
/// <param name="Marker">The treatment glyph a markers layer draws for it, or null.</param>
/// <param name="Setting">A value of the profile's settings, which no derived layer takes as a source.</param>
public sealed record CustomReportField(
    [property: Required] string Name,
    [property: Required] string Label,
    [property: Required] string Kind,
    string? Unit,
    [property: Required] string Description,
    string? Scope,
    [property: Required] bool Permitted,
    string? Aggregate,
    string? Marker,
    [property: Required] bool Setting);

/// <summary>A kind of panel that may show a dataset, and the fields it shows when it names none.</summary>
/// <param name="Name">The kind, as a spec names it.</param>
/// <param name="Columns">The fields a panel of the kind shows when it names none, in order.</param>
/// <param name="OnRequest">The fields it shows only when it names them (<c>ReportField.OnRequest</c>), apart from <paramref name="Columns"/>.</param>
public sealed record CustomReportDatasetPanelKind(
    [property: Required] string Name,
    [property: Required] IReadOnlyList<string> Columns,
    [property: Required] IReadOnlyList<string> OnRequest);

/// <summary>A mark that may draw a dataset.</summary>
/// <param name="Name">The name a spec gives the mark.</param>
/// <param name="DefaultBindings">The bindings a new layer starts with, as the validator normalises them.</param>
/// <param name="Bindings">The bindings this mark takes and the fields of the dataset each may name.</param>
public sealed record CustomReportDatasetMark(
    [property: Required] string Name,
    [property: Required] CustomReportLayerBindings DefaultBindings,
    [property: Required] IReadOnlyList<CustomReportBindingSlot> Bindings);

/// <summary>A layer's bindings, as a spec writes them.</summary>
public sealed record CustomReportLayerBindings(
    string? X,
    IReadOnlyList<string>? Y,
    IReadOnlyList<string>? Edges,
    string? Series,
    string? Fit,
    bool? Stacked,
    string? Orientation,
    string? Start,
    string? End,
    string? Category,
    string? Reached = null);

/// <summary>One binding a mark takes over a dataset.</summary>
/// <param name="Key">The bindings key: x, y, edges, series, fit, stacked, orientation, start, end, category or reached.</param>
/// <param name="Label">What the binding is, in words.</param>
/// <param name="Input">field (one field), fields (an ordered list), boolean or choice.</param>
/// <param name="Fields">The fields it may name, for field and fields.</param>
/// <param name="Counts">The numbers of fields it takes, for fields: [2, 4] for a band's edges; empty for any number from one.</param>
/// <param name="Required">Whether a layer must give it; a missing optional one is left out.</param>
/// <param name="Choices">The values it takes, for choice.</param>
public sealed record CustomReportBindingSlot(
    [property: Required] string Key,
    [property: Required] string Label,
    [property: Required] string Input,
    [property: Required] IReadOnlyList<string> Fields,
    [property: Required] IReadOnlyList<int> Counts,
    [property: Required] bool Required,
    [property: Required] IReadOnlyList<CustomReportChoice> Choices);

/// <summary>A value a choice takes, with its words.</summary>
public sealed record CustomReportChoice([property: Required] string Value, [property: Required] string Label);

/// <summary>A spec the builder offers as a start.</summary>
/// <param name="Id">Names the template in a request to run it.</param>
/// <param name="Name">Its title in words.</param>
/// <param name="Description">What the report shows, in words.</param>
/// <param name="Spec">The normalised spec.</param>
public sealed record CustomReportTemplate([property: Required] string Id, [property: Required] string Name, [property: Required] string Description, [property: Required] JsonElement Spec);

/// <summary>The report builder's catalogue and templates, for the request's caller.</summary>
public interface ICustomReportCatalogue
{
    Task<CustomReportCatalogue> CatalogueAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomReportTemplate>> TemplatesAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Builds the catalogue from the registered datasets, marks and ops. It reads no data: what it says
/// is the same for every caller but whether the caller may read each dataset and field, the glucose unit and the
/// caller's HbA1c unit.
/// </summary>
internal sealed class ReportCatalogue(
    IReportDatasetRegistry registry,
    ReportSpecValidator validator,
    IHttpContextAccessor httpContextAccessor,
    ITenantGlucoseUnits glucoseUnits,
    IOptions<MvcJsonOptions> jsonOptions,
    ReportRenderer renderer) : ICustomReportCatalogue
{
    private static readonly IReadOnlyList<CustomReportChoice> Orientations =
        [new CustomReportChoice("vertical", "Vertical"), new CustomReportChoice("horizontal", "Horizontal")];

    public async Task<CustomReportCatalogue> CatalogueAsync(CancellationToken cancellationToken) =>
        Build(
            httpContextAccessor.HttpContext?.GetGrantedScopes() ?? new HashSet<string>(),
            await glucoseUnits.UsesMmolAsync(cancellationToken),
            await renderer.ReadsA1cInMmolMolAsync(cancellationToken));

    public async Task<IReadOnlyList<CustomReportTemplate>> TemplatesAsync(CancellationToken cancellationToken)
    {
        var useMmol = await glucoseUnits.UsesMmolAsync(cancellationToken);
        return [.. ReportTemplates.Normalised(validator, useMmol).Select(t => new CustomReportTemplate(
            t.Template.Id,
            t.Template.Name,
            t.Template.Description,
            JsonSerializer.SerializeToElement(t.Spec, jsonOptions.Value.JsonSerializerOptions)))];
    }

    internal CustomReportCatalogue Build(IReadOnlySet<string> grantedScopes, bool useMmol, bool a1cMmolMol = false) => new(
        ReportSpec.MaxPanels,
        ReportSpec.MaxTracks,
        ReportSpec.MaxLayers,
        ReportSpec.MaxUnitsPerTrack,
        ReportSpec.MaxReads,
        ReportSpec.MaxTitleLength,
        ReportSpec.MaxRangeHours,
        ReportSpecStore.MaxNameLength,
        ReportGrid.MaxMinutes,
        [.. Enum.GetValues<ReportPanelKind>().Select(k => new CustomReportPanelKind(EnumWireNames<ReportPanelKind>.Of(k), PanelKindLabel(k)))],
        [.. ReportMarks.All.Select(m => new CustomReportMark(
            EnumWireNames<ReportMark>.Of(m),
            ReportMarks.Label(m),
            ReportMarks.HasAxis(m),
            [.. ReportMarks.XKinds(m).Select(EnumWireNames<ReportXKind>.Of)],
            [.. ReportMarks.Slots(m).Select(s => new CustomReportMarkSlot(s.Key, s.Label, s.Input, s.Accepts, s.Counts, s.Required))]))],
        [.. ReportDerivedOps.All.Select(Op)],
        [.. registry.All.Select(dataset => Describe(dataset, grantedScopes, useMmol, a1cMmolMol))],
        ReportWorkspace.Build(registry, grantedScopes, a1cMmolMol),
        FlagFactEntries(registry, grantedScopes));

    /// <summary>
    /// Every flag fact of <paramref name="registry"/>, in dataset order, each field's <c>Permitted</c> by
    /// <paramref name="grantedScopes"/>.
    /// </summary>
    internal static IReadOnlyList<CustomReportFlagFact> FlagFactEntries(IReportDatasetRegistry registry, IReadOnlySet<string> grantedScopes) =>
        [.. registry.All.SelectMany(dataset => FlagFacts.Of(dataset).Select(field => new CustomReportFlagFact(
            dataset.Name,
            Field(field.ResolveUnit(useMmol: false), dataset, grantedScopes),
            EnumWireNames<ReportFlagFactKind>.Of(field.FlagFact!.Kind),
            field.FlagFact.Range == ReportRangeFamily.None ? null : EnumWireNames<ReportRangeFamily>.Of(field.FlagFact.Range),
            FlagFacts.Scopes(dataset, field),
            field.FlagFact.Kind == ReportFlagFactKind.Period ? FlagFacts.MaxDays : null,
            field.Glucose,
            field.FlagFact.Band)))];

    internal static string PanelKindLabel(ReportPanelKind kind) => kind switch
    {
        ReportPanelKind.Chart => "Chart",
        ReportPanelKind.StatTiles => "Figures",
        ReportPanelKind.Table => "Table",
        ReportPanelKind.Comparison => "Comparison",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>An op's spec with every option that adds output fields switched on, so its marks and fields are the most it offers.</summary>
    internal static ReportDerivedSpec Widest(IReportDerivedOp op) =>
        Activator.CreateInstance(op.SpecType) is TrendSpec trend ? trend with { Confidence = true } : (ReportDerivedSpec)Activator.CreateInstance(op.SpecType)!;

    private static CustomReportOp Op(IReportDerivedOp op)
    {
        var spec = Widest(op);
        return new CustomReportOp(
            op.Name,
            op.Label,
            op.Description,
            op.SourceCount,
            ReportParametersSchema.ForOp(op.SpecType),
            op.XRule,
            op.UnitRule,
            [.. op.SourceXKinds.Select(EnumWireNames<ReportXKind>.Of)],
            [.. op.SourceXKinds.Select(k => EnumWireNames<ReportXKind>.Of(op.OutputXKind(k)))],
            ["number", "percent"],
            [.. op.Marks(spec).Select(m => new CustomReportOpMark(EnumWireNames<ReportMark>.Of(m), Wire(op.DefaultBindings(m, spec))))]);
    }

    private CustomReportDataset Describe(IReportDataset dataset, IReadOnlySet<string> granted, bool useMmol, bool a1cMmolMol)
    {
        var permitted = Scope.Satisfies(granted, dataset.RequiredScope);
        var chartFields = dataset.FieldsFor(ReportPanelKind.Chart).Where(f => !f.Companion).ToList();
        return new CustomReportDataset(
            dataset.Name,
            dataset.Label,
            dataset.Description,
            dataset.RequiredScope,
            permitted,
            ReportParametersSchema.For(dataset.ParametersType),
            [.. dataset.Fields.Select(f => Field(f.ResolveUnit(useMmol, a1cMmolMol), dataset, granted))],
            [.. dataset.Marks.SelectMany(ReportMarks.XKinds).Distinct()
                .Where(k => chartFields.Any(f => f.AxisKind == k)).Select(EnumWireNames<ReportXKind>.Of)],
            [.. dataset.PanelKinds.Select(k => new CustomReportDatasetPanelKind(
                EnumWireNames<ReportPanelKind>.Of(k),
                [.. dataset.FieldsFor(k).Where(f => !f.Companion && !f.OnRequest).Select(f => f.Name)],
                [.. dataset.FieldsFor(k).Where(f => !f.Companion && f.OnRequest).Select(f => f.Name)]))],
            [.. dataset.Marks.Select(m => new CustomReportDatasetMark(EnumWireNames<ReportMark>.Of(m), DefaultBindings(dataset, m, useMmol), Slots(dataset, m)))],
            dataset.DefaultRange.TotalHours,
            dataset.MaxRange.TotalHours,
            $"This data covers at most {ReportSpecValidator.Describe(dataset.MaxRange)}.",
            dataset.MaxPanelsPerReport,
            dataset.SeriesField,
            dataset.SeriesParameter,
            dataset.SeriesField is null ? null : dataset.SeriesCount((ReportDatasetParameters)Activator.CreateInstance(dataset.ParametersType)!));
    }

    private static CustomReportField Field(ReportField f, IReportDataset dataset, IReadOnlySet<string> granted) => new(
        f.Name, f.Label, EnumWireNames<ReportFieldKind>.Of(f.Kind), f.Unit, f.Description, f.Scope,
        Scope.Satisfies(granted, dataset.RequiredScope) && (f.Scope is null || Scope.Satisfies(granted, f.Scope)),
        f.Aggregate is { } aggregate ? EnumWireNames<ReportAggregate>.Of(aggregate) : null,
        f.Marker is { } marker ? EnumWireNames<ReportMarkerKind>.Of(marker) : null,
        f.Setting != ReportSetting.None);

    /// <summary>
    /// The bindings a new layer of <paramref name="dataset"/> drawn as <paramref name="mark"/> starts with, normalised by the
    /// validator. A dataset whose own <see cref="IReportDataset.ValidateLayer"/> refuses a layer with no parameter starts it with
    /// the dataset's own defaults; any other refusal throws.
    /// </summary>
    internal CustomReportLayerBindings DefaultBindings(IReportDataset dataset, ReportMark mark, bool useMmol)
    {
        var hours = (int)Math.Max(1, Math.Min(dataset.DefaultRange.TotalHours, dataset.MaxRange.TotalHours));
        var spec = new Dictionary<string, object?>
        {
            ["version"] = ReportSpec.CurrentVersion,
            ["panels"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["kind"] = "chart",
                    ["range"] = new { hours },
                    ["tracks"] = new object[]
                    {
                        new { layers = new object[] { new { dataset = new { name = dataset.Name }, mark = EnumWireNames<ReportMark>.Of(mark) } } },
                    },
                },
            },
        };
        var validation = validator.Validate(JsonSerializer.SerializeToElement(spec), useMmol);
        if (validation.Spec is null && dataset.RefusesLayerWithoutParameters(mark) && dataset.DefaultBindings(mark) is { } own)
            return Wire(own);
        var normalised = validation.Spec?.Panels[0].Tracks?[0].Layers[0].Bindings
            ?? throw new InvalidOperationException(
                $"{dataset.Name} as {EnumWireNames<ReportMark>.Of(mark)} has no default bindings: " + string.Join("; ", validation.Errors));
        return Wire(normalised);
    }

    internal static CustomReportLayerBindings Wire(ReportLayerBindings b) => new(
        b.X, b.Y, b.Edges, b.Series, b.Fit, b.Stacked,
        b.Orientation is { } o ? EnumWireNames<ReportBarOrientation>.Of(o) : null,
        b.Start, b.End, b.Category, b.Reached);

    /// <summary>The bindings <paramref name="mark"/> takes over <paramref name="dataset"/>, as the validator checks them.</summary>
    internal static IReadOnlyList<CustomReportBindingSlot> Slots(IReportDataset dataset, ReportMark mark)
    {
        var fields = dataset.FieldsFor(ReportPanelKind.Chart).Where(f => !f.Companion).ToList();
        return [.. ReportMarks.Slots(mark).Select(slot => new CustomReportBindingSlot(
            slot.Key,
            slot.Label,
            slot.Input,
            slot.Input is "field" or "fields" ? [.. fields.Where(f => ReportMarks.Accepts(slot, f)).Select(f => f.Name)] : [],
            slot.Counts,
            slot.Required,
            slot.Key == "orientation" ? Orientations : []))];
    }
}
