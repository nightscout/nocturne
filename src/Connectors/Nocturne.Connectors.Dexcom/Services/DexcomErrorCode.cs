using System.Text.Json;

namespace Nocturne.Connectors.Dexcom.Services;

/// <summary>The <c>Code</c> field Dexcom Share names a failure by in the body of a failed request.</summary>
internal static class DexcomErrorCode
{
    /// <returns>The code, or null when <paramref name="body"/> names none.</returns>
    internal static string? Read(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("Code", out var code)
                   && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
