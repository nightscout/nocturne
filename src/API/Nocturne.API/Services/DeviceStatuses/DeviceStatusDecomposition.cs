using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>The decomposition of a batch of device statuses, with what each status wrote.</summary>
internal sealed class DeviceStatusDecomposition : GroupedDecomposition
{
    private readonly HashSet<DeviceStatus> _invalidated = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(DeviceStatus Status, StateSpanCategory Stored)> _spansKept = [];
    private readonly Dictionary<DeviceStatus, string> _rejected = new(ReferenceEqualityComparer.Instance);

    /// <summary>The statuses sent with <c>isValid: false</c> that deleted the live status their id names.</summary>
    internal IReadOnlySet<DeviceStatus> Invalidated => _invalidated;

    internal void AddInvalidated(DeviceStatus status) => _invalidated.Add(status);

    /// <summary>
    /// The id reads serve the status at <paramref name="index"/> under when no snapshot was stored for it: that of its
    /// extras, which hold no uploaded id.
    /// </summary>
    internal string? ExtrasIdOf(int index) =>
        index < Groups.Count
            ? CreatedRecords.Concat(UnchangedRecords).OfType<DeviceStatusExtras>()
                .FirstOrDefault(extras => GroupOf(extras) == Groups[index])?.Id.ToString()
            : null;

    /// <summary>The statuses refused whole, of which nothing was written, each with why.</summary>
    internal IReadOnlyDictionary<DeviceStatus, string> Rejected => _rejected;

    internal void Reject(DeviceStatus status, string reason) => _rejected.TryAdd(status, reason);

    /// <summary>
    /// The statuses, each with the category of a stored span that was kept in place of the one its fold makes
    /// (<see cref="Core.Contracts.Repositories.UploadSpanLimit"/>). Their snapshots are stored.
    /// </summary>
    internal IReadOnlySet<(DeviceStatus Status, StateSpanCategory Stored)> SpansKept => _spansKept;

    internal void KeepSpan(DeviceStatus status, StateSpanCategory stored) => _spansKept.Add((status, stored));

    /// <summary>The statuses whose id held a stored status before the batch wrote.</summary>
    internal IReadOnlySet<DeviceStatus> Stored { get; set; } = new HashSet<DeviceStatus>();
}
