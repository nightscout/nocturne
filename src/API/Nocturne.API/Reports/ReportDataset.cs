using Nocturne.API.Controllers.V4.Base;

namespace Nocturne.API.Reports;

/// <summary>
/// A dataset whose <c>dataset</c> object binds to <typeparamref name="TParameters"/>, which names it
/// (<see cref="ReportDatasetParameters.NameOf"/>). Every member of <see cref="IReportDataset"/> is declared here:
/// a dataset's member takes the place of an interface default only as an override of one this class declares.
/// </summary>
internal abstract class ReportDataset<TParameters> : IReportDataset
    where TParameters : ReportDatasetParameters
{
    public string Name { get; } = ReportDatasetParameters.NameOf(typeof(TParameters));

    public abstract string Label { get; }

    public abstract string Description { get; }

    public Type ParametersType => typeof(TParameters);

    public abstract string RequiredScope { get; }

    public abstract IReadOnlyList<ReportField> Fields { get; }

    public abstract IReadOnlyList<ReportPanelKind> PanelKinds { get; }

    public abstract IReadOnlyList<ReportMark> Marks { get; }

    public virtual IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) => Fields;

    public virtual ReportLayerBindings? DefaultBindings(ReportMark mark) => null;

    public ReportLayerBindings? DefaultBindings(ReportMark mark, ReportDatasetParameters parameters) =>
        DefaultBindings(mark, (TParameters)parameters);

    public virtual ReportLayerBindings? DefaultBindings(ReportMark mark, TParameters parameters) => DefaultBindings(mark);

    public abstract TimeSpan DefaultRange { get; }

    public virtual TimeSpan MaxRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public int SeriesCount(ReportDatasetParameters parameters) => SeriesCount((TParameters)parameters);

    public virtual int SeriesCount(TParameters parameters) => 1;

    public virtual string? SeriesField => null;

    public virtual string? SeriesParameter => null;

    public virtual string? ReadVariant(ReportReadShape shape) => null;

    public virtual ReportReadShape PanelShape(IReadOnlyList<string> columns) => ReportReadShape.Panel;

    public virtual bool FoldsWhole => false;

    public string? SharedRead(ReportDatasetParameters parameters) => SharedRead((TParameters)parameters);

    public virtual string? SharedRead(TParameters parameters) => null;

    public virtual IReadOnlyList<string>? RowSentenceAbout => null;

    public string? LayerTitle(ReportDatasetParameters parameters, IReadOnlySet<string> granted) => LayerTitle((TParameters)parameters, granted);

    public virtual string? LayerTitle(TParameters parameters, IReadOnlySet<string> granted) => null;

    public virtual IEnumerable<IReadOnlyDictionary<string, object?>> SeriesRows(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int series) => rows;

    public virtual int MaxPanelsPerReport => ReportSpec.MaxReads;

    public abstract int PointBudget { get; }

    public IEnumerable<(string Field, string Message)> Validate(ReportDatasetParameters parameters) => Validate((TParameters)parameters);

    public virtual IEnumerable<(string Field, string Message)> Validate(TParameters parameters) => [];

    public IEnumerable<(string Field, string Message)> ValidateLayer(
        ReportDatasetParameters parameters, ReportMark mark, IReadOnlySet<string> sentBindings) =>
        ValidateLayer((TParameters)parameters, mark, sentBindings);

    public virtual IEnumerable<(string Field, string Message)> ValidateLayer(
        TParameters parameters, ReportMark mark, IReadOnlySet<string> sentBindings) => [];

    public bool RefusesLayerWithoutParameters(ReportMark mark) =>
        ValidateLayer((TParameters)Activator.CreateInstance(typeof(TParameters))!, mark, new HashSet<string>()).Any();

    public virtual IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings) => [];

    public IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings, ReportDatasetParameters parameters) =>
        ValidateBindings(bindings, (TParameters)parameters);

    public virtual IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings, TParameters parameters) =>
        ValidateBindings(bindings);

    public Task<ReportDatasetOutput> RunAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        RunAsync((TParameters)request.Parameters, request, cancellationToken);

    public abstract Task<ReportDatasetOutput> RunAsync(TParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken);
}
