namespace Nocturne.Core.Contracts.V4;

/// <summary>A live record a connector copied: the id it copied it under, its time, and whether it can hold a person's edit.</summary>
public sealed record CopiedRecord(string LegacyId, DateTime At, bool EditedByPerson);
