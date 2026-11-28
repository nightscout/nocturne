namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks a JSON document column whose update diff records each changed leaf, keyed
/// <c>{Property}.{path}</c> (<c>ConfigJson.settings.showAlerts</c>), in place of the whole document
/// before and after. A string longer than <see cref="MaxStringLength"/> is recorded by its length,
/// in the diff and in the delete and restore snapshots, so a large value written once is not copied
/// into every audit row.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AuditJsonDiffAttribute : Attribute
{
    public const int MaxStringLength = 256;
}
