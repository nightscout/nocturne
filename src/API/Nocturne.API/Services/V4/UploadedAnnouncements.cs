using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The treatments flagged as an announcement that a write under way stores for the first time. One is stored as records
/// of several tables, each committed and reported on its own, so the first record reported takes the announcement of the
/// whole treatment (<see cref="Take"/>): a write that stops after it has then sent it, and the upload that completes it
/// finds the treatment stored and sends nothing. A write that stops between a commit and its report sends nothing, and
/// neither does that upload. Ambient, as the repositories that report a record know nothing of its
/// treatment.
/// </summary>
internal sealed class UploadedAnnouncements : IDisposable
{
    private static readonly AsyncLocal<UploadedAnnouncements?> Ambient = new();

    private readonly UploadedAnnouncements? _prior = Ambient.Value;
    private readonly Dictionary<string, (int Index, Treatment Treatment)> _untold = new(StringComparer.Ordinal);

    private UploadedAnnouncements()
    {
    }

    /// <summary>Those of the write under way, or null outside one, where a record speaks for itself.</summary>
    public static UploadedAnnouncements? Current => Ambient.Value;

    /// <param name="uploads">The treatments flagged as an announcement that are written, each with its index in the write and its correlation id.</param>
    /// <param name="stored">The legacy ids any part of a treatment is stored under.</param>
    public static UploadedAnnouncements Open(IEnumerable<(int Index, Treatment Treatment, Guid CorrelationId)> uploads, IEnumerable<string> stored)
    {
        var announcements = new UploadedAnnouncements();
        var held = stored.Select(id => LegacyIdCase.Stored(id)!).ToHashSet(StringComparer.Ordinal);
        foreach (var (index, treatment, correlationId) in uploads)
        {
            var key = KeyOf(treatment.Id, correlationId)!;
            if (!held.Contains(key))
                announcements._untold[key] = (index, treatment);
        }

        return Ambient.Value = announcements;
    }

    /// <summary>The treatment a new record belongs to, or null when it is announced already or is none.</summary>
    public Treatment? Take(string? legacyId, Guid? correlationId) =>
        KeyOf(legacyId, correlationId) is { } key && _untold.Remove(key, out var untold) ? untold.Treatment : null;

    /// <summary>Leaves out the treatment at <paramref name="index"/>, which another write announces.</summary>
    public void Settle(int index)
    {
        if (_untold.FirstOrDefault(u => u.Value.Index == index).Key is { } key)
            _untold.Remove(key);
    }

    private static string? KeyOf(string? legacyId, Guid? correlationId) =>
        LegacyIdCase.Stored(legacyId) is { Length: > 0 } id ? id : correlationId?.ToString();

    public void Dispose() => Ambient.Value = _prior;
}
