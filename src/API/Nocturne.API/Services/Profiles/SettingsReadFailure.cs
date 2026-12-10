using System.Text.Json;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Tells a settings read that failed because the store is down or a stored column is unreadable, which a
/// caller that must keep answering can recover from, from a defect, which reaches the error handler.
/// </summary>
internal static class SettingsReadFailure
{
    /// <summary>
    /// Whether <paramref name="ex"/> is a failure of the database (<see cref="StoreFailure.Is"/>) or a stored
    /// column that does not read as its section (<see cref="JsonException"/>). Cancellation is neither.
    /// </summary>
    public static bool Is(Exception ex) => StoreFailure.Is(ex) || ex is JsonException;
}
