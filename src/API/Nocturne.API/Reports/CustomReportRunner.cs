using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Nocturne.Core.Contracts.Audit;
using MvcJsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;

namespace Nocturne.API.Reports;

/// <summary>
/// Runs a spec the web app sends for the request's caller: validated, run under the caller's
/// scopes, history clamp and reader, and written to the read audit.
/// </summary>
public interface ICustomReportRunner
{
    Task<CustomReportRunResponse> RunAsync(CustomReportRunRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the server's template <paramref name="id"/> over the run's range and in its unit, audited as any run is; null
    /// for a template the server does not have.
    /// </summary>
    Task<CustomReportRunResponse?> RunTemplateAsync(string id, CustomReportTemplateRun run, CancellationToken cancellationToken);

    /// <summary>The spec normalised, or what to change, as a run would give them: reads no data and writes no read audit.</summary>
    Task<CustomReportValidateResponse> ValidateAsync(CustomReportValidateRequest request, CancellationToken cancellationToken);
}

internal sealed class CustomReportRunner(
    ReportSpecValidator validator,
    ReportRenderer renderer,
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider services,
    ReportReadLog readLog,
    IAuditContext audit,
    IOptions<MvcJsonOptions> jsonOptions) : ICustomReportRunner
{
    /// <summary>The read-audit row's endpoint.</summary>
    public const string AuditEndpoint = "POST /api/v4/reports/custom/run";

    /// <summary>The read-audit row's endpoint for a builder preview: the same read, told apart from viewing a report.</summary>
    public const string PreviewAuditEndpoint = "POST /api/v4/reports/custom/run (preview)";

    /// <summary>The read-audit row's endpoint for a run of one of the server's templates.</summary>
    public const string TemplateAuditEndpoint = "GET /api/v4/reports/custom/templates/{id}/run";

    private JsonSerializerOptions Json => jsonOptions.Value.JsonSerializerOptions;

    public async Task<CustomReportRunResponse> RunAsync(CustomReportRunRequest request, CancellationToken cancellationToken)
    {
        if (request.Spec is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } spec)
            return await RefusedAsync(null, ReportSpecStore.SendASpec, request.Preview, cancellationToken);
        if (!ReportSpec.WithinLimit(spec))
            return await RefusedAsync(null, ReportSpec.TooLarge, request.Preview, cancellationToken);

        var validation = validator.Validate(
            ReportSpecRewriter.Current.Rewrite(spec), await renderer.UsesMmolAsync(cancellationToken), await renderer.ReadsA1cInMmolMolAsync(cancellationToken));
        if (!validation.IsValid)
        {
            // An invalid spec read nothing: a 400 row with no categories.
            await AuditAsync(spec, StatusCodes.Status400BadRequest, EndpointOf(request.Preview), cancellationToken);
            return Refused(spec, [.. ReportSpecStore.Errors(validation)]);
        }

        return await RenderAsync(validation.Spec!, null, EndpointOf(request.Preview), cancellationToken);
    }

    public async Task<CustomReportRunResponse?> RunTemplateAsync(string id, CustomReportTemplateRun run, CancellationToken cancellationToken)
    {
        if (ReportTemplates.All.FirstOrDefault(t => t.Id == id) is not { } template)
            return null;

        var node = JsonSerializer.SerializeToNode(template.Spec)!.AsObject();
        if (run.Hours is not null || run.From is not null || run.To is not null)
        {
            var range = new JsonObject();
            if (run.Hours is { } hours) range["hours"] = hours;
            if (run.From is { } from) range["from"] = from;
            if (run.To is { } to) range["to"] = to;
            node["range"] = range;
        }
        if (run.Periods is { } periods)
            ComparePeriods(node, periods);
        var spec = JsonSerializer.SerializeToElement(node);
        if (run.Units is not null && run.UseMmol is null)
        {
            await AuditAsync(spec, StatusCodes.Status400BadRequest, TemplateAuditEndpoint, cancellationToken);
            return Refused(spec, new CustomReportSpecError("units", $"Send units as {string.Join(" or ", CustomReportTemplateRun.UnitNames)}."));
        }

        var useMmol = run.UseMmol ?? await renderer.UsesMmolAsync(cancellationToken);
        var validation = validator.Validate(spec, useMmol);
        if (!validation.IsValid)
        {
            await AuditAsync(spec, StatusCodes.Status400BadRequest, TemplateAuditEndpoint, cancellationToken);
            return Refused(spec, [.. ReportSpecStore.Errors(validation)]);
        }
        return await RenderAsync(validation.Spec!, useMmol, TemplateAuditEndpoint, cancellationToken);
    }

    /// <summary>
    /// Puts <paramref name="periods"/> in place of the periods each period comparison panel of a template's spec names;
    /// the validator then checks them as it checks any spec's.
    /// </summary>
    internal static void ComparePeriods(JsonObject spec, CustomReportTemplatePeriods periods)
    {
        static JsonObject Period(CustomReportTemplatePeriod period)
        {
            var day = new JsonObject
            {
                ["from"] = period.From.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["to"] = period.To.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (period.Label is { } label) day["label"] = label;
            return day;
        }

        foreach (var panel in spec["panels"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if (panel["dataset"] is not JsonObject dataset || (string?)dataset["name"] != Datasets.PeriodComparisonParameters.Name)
                continue;
            dataset.Remove("preset");
            dataset.Remove("a");
            dataset.Remove("b");
            if (periods.Preset is { } preset) dataset["preset"] = preset;
            if (periods.A is { } a) dataset["a"] = Period(a);
            if (periods.B is { } b) dataset["b"] = Period(b);
        }
    }

    /// <summary>Runs a valid spec and audits what it read, whether it finished or failed.</summary>
    private async Task<CustomReportRunResponse> RenderAsync(ReportSpec spec, bool? useMmol, string endpoint, CancellationToken cancellationToken)
    {
        var normalised = JsonSerializer.SerializeToElement(spec, Json);
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            var report = await renderer.RunAsync(spec, useMmol, cancellationToken);
            status = StatusCodes.Status200OK;
            return new CustomReportRunResponse(JsonSerializer.SerializeToElement(report, Json), normalised, []);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                await AuditAsync(normalised, status, endpoint, cancellationToken);
        }
    }

    private static string EndpointOf(bool preview) => preview ? PreviewAuditEndpoint : AuditEndpoint;

    public async Task<CustomReportValidateResponse> ValidateAsync(CustomReportValidateRequest request, CancellationToken cancellationToken)
    {
        if (request.Spec is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } spec)
            return new CustomReportValidateResponse(null, [new CustomReportSpecError("spec", ReportSpecStore.SendASpec)]);
        if (!ReportSpec.WithinLimit(spec))
            return new CustomReportValidateResponse(spec, [new CustomReportSpecError("spec", ReportSpec.TooLarge)]);

        var validation = validator.Validate(
            ReportSpecRewriter.Current.Rewrite(spec), await renderer.UsesMmolAsync(cancellationToken), await renderer.ReadsA1cInMmolMolAsync(cancellationToken));
        return validation.IsValid
            ? new CustomReportValidateResponse(JsonSerializer.SerializeToElement(validation.Spec, Json), [])
            : new CustomReportValidateResponse(spec, [.. ReportSpecStore.Errors(validation)]);
    }

    private static CustomReportRunResponse Refused(JsonElement? spec, params CustomReportSpecError[] errors) =>
        new(null, spec, errors);

    /// <summary>A run refused before the spec could be read: audited as a 400 that read nothing.</summary>
    private async Task<CustomReportRunResponse> RefusedAsync(JsonElement? spec, string message, bool preview, CancellationToken cancellationToken)
    {
        await AuditAsync(spec, StatusCodes.Status400BadRequest, EndpointOf(preview), cancellationToken);
        return Refused(spec, new CustomReportSpecError("spec", message));
    }

    private Task AuditAsync(JsonElement? spec, int status, string endpoint, CancellationToken cancellationToken)
    {
        var http = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("A custom report ran outside an HTTP request.");
        var arguments = spec is { } sent ? ReportReadAudit.SpecArgument(sent) : null;
        return ReportReadAudit.WriteAsync(services, http, endpoint, tenantId => ReportReadAudit.BuildEntry(
            tenantId, endpoint, arguments, status, readLog, audit, http, DateTime.UtcNow), cancellationToken);
    }
}
