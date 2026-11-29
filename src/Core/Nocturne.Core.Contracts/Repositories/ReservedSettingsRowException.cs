namespace Nocturne.Core.Contracts.Repositories;

/// <summary>A write to a settings row Nocturne owns, which the v3 settings collection does not write.</summary>
/// <remarks>An <see cref="ArgumentException"/> so a caller that already catches that type is unchanged.</remarks>
public sealed class ReservedSettingsRowException(string message, string paramName)
    : ArgumentException(message, paramName);
