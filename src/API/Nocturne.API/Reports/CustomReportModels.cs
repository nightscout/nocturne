using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Reports;

/// <summary>A saved custom report as the list shows it.</summary>
/// <param name="Id">Names the report in every request about it.</param>
/// <param name="Name">The name it was saved under.</param>
/// <param name="UpdatedAt">When its name or spec last changed.</param>
/// <param name="PanelCount">How many panels the stored spec lists; 0 when it lists none.</param>
/// <param name="CanEdit">Whether the caller may rename and delete it (<see cref="CustomReportEditor"/>).</param>
public sealed record CustomReportSummary(Guid Id, string Name, DateTime UpdatedAt, int PanelCount, bool CanEdit);

/// <summary>
/// The caller a write is checked against: its subject, and whether it may change any member's
/// report (an owner or a holder of <c>tenant.settings</c>). Anyone else changes only the reports
/// they created.
/// </summary>
public sealed record CustomReportEditor(Guid? SubjectId, bool EditsAll)
{
    public bool CanEdit(Guid? createdBy) => EditsAll || (SubjectId is { } subject && createdBy == subject);
}

/// <summary>One thing wrong with a spec: where (<c>panels[1].bindings.y</c>) and what to change.</summary>
public sealed record CustomReportSpecError(string Path, string Message);

/// <summary>A saved custom report.</summary>
/// <param name="Id">Names the report in every request about it.</param>
/// <param name="Name">The name it was saved under.</param>
/// <param name="CreatedAt">When it was first saved.</param>
/// <param name="UpdatedAt">When its name or spec last changed. A write can send it back, to be refused when the report changed since.</param>
/// <param name="Spec">
/// The spec rewritten to the current version and normalised; as stored when it is no longer valid,
/// and then <paramref name="Errors"/> says why.
/// </param>
/// <param name="Errors">What is wrong with the stored spec now; empty when it is valid.</param>
/// <param name="CanEdit">Whether the caller may rename and delete it.</param>
public sealed record CustomReport(
    Guid Id,
    string Name,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    JsonElement Spec,
    IReadOnlyList<CustomReportSpecError> Errors,
    bool CanEdit);

/// <summary>
/// A run of one of the server's templates (<see cref="ReportTemplates"/>) over a range in place of its own: the last
/// <paramref name="Hours"/>, or <paramref name="From"/> to <paramref name="To"/>; neither keeps the template's.
/// </summary>
/// <param name="Hours">The length of a range that ends now, in hours; null with no such range.</param>
/// <param name="From">The start of the range; null with no fixed range.</param>
/// <param name="To">The end of the range; null with no fixed range.</param>
/// <param name="Units">The glucose unit to write values in, <c>mg/dl</c> or <c>mmol</c>: the viewer's; the tenant's when null.</param>
public sealed record CustomReportTemplateRun(int? Hours, DateTimeOffset? From, DateTimeOffset? To, string? Units)
{
    /// <summary>
    /// The periods the template's period comparison panels compare, in place of theirs: a preset's name
    /// (<c>last14-prior14</c> and so on), or period A and period B; null keeps the template's.
    /// </summary>
    public CustomReportTemplatePeriods? Periods { get; init; }

    /// <summary>The units a template run may be asked for, as the web app names them.</summary>
    public static readonly IReadOnlyList<string> UnitNames = EnumWireNames.Names(typeof(GlucoseUnitsPreference)).ToArray();

    /// <summary>Whether the run is in mmol/L, false for mg/dL, null for the tenant's unit or a unit not known.</summary>
    internal bool? UseMmol => EnumWireNames<GlucoseUnitsPreference>.Parse(Units) switch
    {
        GlucoseUnitsPreference.Mmol => true,
        GlucoseUnitsPreference.MgDl => false,
        _ => null,
    };
}

/// <summary>
/// The two periods a comparison compares: <paramref name="Preset"/>, or <paramref name="A"/> and <paramref name="B"/>, each
/// as the period comparison dataset takes them.
/// </summary>
public sealed record CustomReportTemplatePeriods(string? Preset, CustomReportTemplatePeriod? A, CustomReportTemplatePeriod? B);

/// <summary>A period of whole local days, both counted, and its name.</summary>
public sealed record CustomReportTemplatePeriod(DateOnly From, DateOnly To, string? Label);

/// <summary>A spec to run.</summary>
public sealed record CustomReportRunRequest
{
    public JsonElement? Spec { get; init; }

    /// <summary>
    /// The run is the report builder's preview of a spec being edited, not a report being viewed;
    /// its read-audit row says so (<see cref="CustomReportRunner.PreviewAuditEndpoint"/>).
    /// </summary>
    public bool Preview { get; init; }
}

/// <summary>
/// A run: the report when the spec is valid, else the errors and, when it could be read, the spec
/// as sent.
/// </summary>
/// <param name="Result">The report result, panel by panel.</param>
/// <param name="Spec">The spec that ran, normalised; or, when it did not, the spec as sent.</param>
/// <param name="Errors">What is wrong with the spec; empty when it ran.</param>
public sealed record CustomReportRunResponse(
    JsonElement? Result,
    JsonElement? Spec,
    IReadOnlyList<CustomReportSpecError> Errors);

/// <summary>A spec to normalise without running it.</summary>
public sealed record CustomReportValidateRequest
{
    public JsonElement? Spec { get; init; }
}

/// <summary>
/// A spec normalised as a run would normalise it, its <c>builder</c> state included; or, when it is not valid, the
/// spec as sent and what to change.
/// </summary>
public sealed record CustomReportValidateResponse(
    JsonElement? Spec,
    IReadOnlyList<CustomReportSpecError> Errors);

public sealed record CustomReportCreateRequest
{
    public string Name { get; init; } = string.Empty;

    public JsonElement? Spec { get; init; }
}

/// <summary>A rename, a new spec, or both; a part left out is unchanged.</summary>
public sealed record CustomReportUpdateRequest
{
    public string? Name { get; init; }

    public JsonElement? Spec { get; init; }

    /// <summary>
    /// The <see cref="CustomReport.UpdatedAt"/> the client read. When it is sent and the report has changed since,
    /// nothing is written and the answer is a 409 whose code is <see cref="CustomReportProblemCodes.Changed"/>. Left
    /// out, the write replaces whatever is stored.
    /// </summary>
    public DateTime? ExpectedUpdatedAt { get; init; }
}

/// <summary>The problem codes the custom report endpoints answer with, which the web app translates.</summary>
public static class CustomReportProblemCodes
{
    /// <summary>The report was changed after the client read it, so the write was refused.</summary>
    public const string Changed = "custom_report_changed";
}

public enum CustomReportWriteStatus
{
    Saved,
    Invalid,
    NotFound,
    NameTaken,

    /// <summary>The caller may not change this report: it is another member's.</summary>
    Forbidden,

    /// <summary>The report was changed after the caller read it, so nothing was written.</summary>
    Changed,
}

public sealed record CustomReportWrite(
    CustomReportWriteStatus Status,
    CustomReport? Report,
    IReadOnlyList<CustomReportSpecError> Errors);
