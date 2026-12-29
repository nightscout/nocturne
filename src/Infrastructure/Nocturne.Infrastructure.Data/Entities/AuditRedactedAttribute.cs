namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Properties marked with this attribute have their values replaced with "[redacted]" in audit log diffs.
/// The fact that a change occurred is recorded, but not the actual values. A row recorded before the
/// property was marked is redacted when the log is read.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class AuditRedactedAttribute : Attribute { }

/// <summary><see cref="AuditRedactedAttribute"/> for properties the entity inherits.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AuditRedactedInheritedAttribute(params string[] properties) : Attribute
{
    public IReadOnlyList<string> Properties { get; } = properties;
}
