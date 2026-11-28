namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks a JSON document column that the mutation audit records value by value, in place of the whole
/// document. An update records each changed value and a delete or restore snapshot records each value,
/// keyed by its path (<c>ConfigJson/settings/showAlerts</c>, <c>ConfigJson/rows[0]/elements[1]/type</c>).
/// What is recorded is bounded: see <see cref="Interceptors.AuditJsonDiff"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AuditJsonDiffAttribute : Attribute
{
    /// <summary>
    /// Object keys whose values are recorded as <c>[redacted]</c> wherever they appear in the document,
    /// so the log records that they changed but not what they hold.
    /// </summary>
    public string[] RedactedKeys { get; set; } = [];
}
