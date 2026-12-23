using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services.ResponseCapture;

/// <summary>
/// The operator's arms and the responses they captured, held in this process's memory only.
/// </summary>
/// <remarks>
/// Raw upstream responses carry a tenant's health data in full, and they are wanted for a day at most
/// to settle a question about a connector, so they are never written to the database: they are bounded
/// here instead. Each capture's body is cut at <see cref="MaxBodyLength"/>, the store holds at most
/// <see cref="Capacity"/> characters of bodies and drops the oldest capture first to make room, and a
/// capture is gone <see cref="Retention"/> after it was taken (no read returns it, and the next call
/// on the store drops it from memory), or when the operator clears it or the process restarts. An arm
/// disarms itself after its count of responses or at its deadline, whichever comes first.
/// </remarks>
public sealed class ConnectorResponseCaptureStore(TimeProvider clock)
{
    public const int MaxResponsesPerArm = 50;

    /// <summary>About 1 MB of memory per capture.</summary>
    public const int MaxBodyLength = 512 * 1024;

    /// <summary>About 16 MB of memory for every capture together.</summary>
    public const long Capacity = 16L * MaxBodyLength;

    /// <summary>How long a capture is kept, and the longest an arm can last.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid TenantId, string ConnectorId), CaptureArm> _arms = [];
    private readonly LinkedList<CapturedResponse> _captures = [];
    private long _held;

    /// <summary>
    /// Arms capture of the next <paramref name="maxResponses"/> responses of a tenant's connector until
    /// <paramref name="until"/>, replacing any arm it already had.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The count is not between 1 and <see cref="MaxResponsesPerArm"/>, or the deadline is not in the
    /// next <see cref="Retention"/>.
    /// </exception>
    public CaptureArm Arm(Guid tenantId, string connectorId, int maxResponses, DateTimeOffset until)
    {
        var now = clock.GetUtcNow();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResponses, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxResponses, MaxResponsesPerArm);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(until, now);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(until, now + Retention);

        var arm = new CaptureArm(tenantId, connectorId, maxResponses, now, until);
        lock (_lock)
        {
            Expire(now);
            _arms[(tenantId, connectorId)] = arm;
        }

        return arm;
    }

    /// <summary>The arm a tenant's connector holds, or <c>null</c> when it holds none.</summary>
    public CaptureArm? GetArm(Guid tenantId, string connectorId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            Expire(now);
            return LiveArm((tenantId, connectorId), now);
        }
    }

    /// <summary>Disarms a tenant's connector. False when it was not armed.</summary>
    public bool Disarm(Guid tenantId, string connectorId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            Expire(now);
            return LiveArm((tenantId, connectorId), now) is not null && _arms.Remove((tenantId, connectorId));
        }
    }

    /// <summary>
    /// Takes one response from the arm a tenant's connector holds, disarming it when that was its last.
    /// False when it holds no arm, so the response is not captured.
    /// </summary>
    public bool TryClaim(Guid tenantId, string connectorId)
    {
        var now = clock.GetUtcNow();
        var key = (tenantId, connectorId);
        lock (_lock)
        {
            Expire(now);
            if (LiveArm(key, now) is not { } arm)
                return false;

            if (arm.RemainingResponses <= 1)
                _arms.Remove(key);
            else
                _arms[key] = arm with { RemainingResponses = arm.RemainingResponses - 1 };
            return true;
        }
    }

    /// <summary>
    /// Keeps a capture, cutting its body at <see cref="MaxBodyLength"/> and dropping the oldest captures
    /// until every body fits in <see cref="Capacity"/>.
    /// </summary>
    public CapturedResponse Add(
        Guid tenantId, string connectorId, string method, string url, int status, string? contentType, string body)
    {
        var now = clock.GetUtcNow();
        var truncated = body.Length > MaxBodyLength;
        var capture = new CapturedResponse(
            Guid.CreateVersion7(),
            tenantId,
            connectorId,
            now,
            method,
            url,
            status,
            contentType,
            ColumnText.Fit(body, MaxBodyLength),
            truncated);

        lock (_lock)
        {
            Expire(now);
            _captures.AddLast(capture);
            _held += capture.Body.Length;
            while (_held > Capacity && _captures.First is { } oldest)
                Drop(oldest);
        }

        return capture;
    }

    /// <summary>A tenant's connector's captures, oldest first.</summary>
    public IReadOnlyList<CapturedResponse> List(Guid tenantId, string connectorId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            Expire(now);
            return [.. _captures.Where(c => c.TenantId == tenantId && c.ConnectorId == connectorId)];
        }
    }

    /// <summary>One of a tenant's connector's captures, or <c>null</c> when it holds none by that id.</summary>
    public CapturedResponse? Get(Guid tenantId, string connectorId, Guid captureId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            Expire(now);
            return _captures.FirstOrDefault(c =>
                c.Id == captureId && c.TenantId == tenantId && c.ConnectorId == connectorId);
        }
    }

    /// <summary>Drops every capture of a tenant's connector, returning how many there were.</summary>
    public int Clear(Guid tenantId, string connectorId)
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            Expire(now);
            var cleared = 0;
            for (var node = _captures.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.TenantId == tenantId && node.Value.ConnectorId == connectorId)
                {
                    Drop(node);
                    cleared++;
                }

                node = next;
            }

            return cleared;
        }
    }

    /// <summary>The characters of body the store holds in memory, expired captures not yet dropped included.</summary>
    internal long HeldLength
    {
        get
        {
            lock (_lock)
                return _held;
        }
    }

    private CaptureArm? LiveArm((Guid, string) key, DateTimeOffset now)
    {
        if (!_arms.TryGetValue(key, out var arm))
            return null;
        if (now < arm.Until)
            return arm;

        _arms.Remove(key);
        return null;
    }

    private void Expire(DateTimeOffset now)
    {
        while (_captures.First is { } oldest && now - oldest.Value.CapturedAt >= Retention)
            Drop(oldest);
    }

    private void Drop(LinkedListNode<CapturedResponse> node)
    {
        _held -= node.Value.Body.Length;
        _captures.Remove(node);
    }
}

/// <summary>
/// An operator's request to capture a tenant's connector's next <c>RemainingResponses</c> responses,
/// disarmed at <c>Until</c> if they are not used up first.
/// </summary>
public sealed record CaptureArm(
    Guid TenantId,
    string ConnectorId,
    int RemainingResponses,
    DateTimeOffset ArmedAt,
    DateTimeOffset Until);

/// <summary>
/// One upstream response a connector received, redacted by <see cref="CaptureRedaction"/>. <c>Truncated</c>
/// says the body was cut at <see cref="ConnectorResponseCaptureStore.MaxBodyLength"/>.
/// </summary>
public sealed record CapturedResponse(
    Guid Id,
    Guid TenantId,
    string ConnectorId,
    DateTimeOffset CapturedAt,
    string Method,
    string Url,
    int Status,
    string? ContentType,
    string Body,
    bool Truncated);
