namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// The text of a value a test takes from a broadcast payload or a notice's metadata. One that is missing
/// throws with its name.
/// </summary>
public static class PayloadText
{
    /// <param name="payload">The payload, or one argument of a broadcast.</param>
    /// <param name="name">What to call the payload when it is missing.</param>
    public static string Of(object? payload, string name) =>
        payload?.ToString() ?? throw new InvalidOperationException($"The payload '{name}' is missing or has no text.");

    public static string TextAt(this IReadOnlyDictionary<string, object>? metadata, string key)
    {
        if (metadata is null)
            throw new InvalidOperationException($"There is no metadata to read '{key}' from.");

        return metadata.TryGetValue(key, out var value) && value?.ToString() is { } text
            ? text
            : throw new InvalidOperationException($"The metadata has no text at '{key}'. Its keys are: {string.Join(", ", metadata.Keys)}.");
    }
}
