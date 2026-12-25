using Nocturne.Widget.Contracts.Helpers;

namespace Nocturne.Widget.Contracts;

/// <summary>What the Widgets host says about a widget when it calls the provider.</summary>
/// <param name="Size">"small", "medium" or "large".</param>
/// <param name="IsActive">Whether the widget is on screen.</param>
public sealed record HostWidget(string Id, string DefinitionId, string Size, bool IsActive);

/// <summary>What the Widgets host keeps about a pinned widget while no provider runs.</summary>
/// <param name="DrawnAt">When the card it shows was sent.</param>
public sealed record HostWidgetInfo(HostWidget Widget, DateTimeOffset DrawnAt, string? CustomState);

/// <summary>The setup or settings card a widget shows in place of its data.</summary>
public enum WidgetSetup
{
    /// <summary>The widget shows its data.</summary>
    None,

    /// <summary>It asks for the address of the server.</summary>
    EnterServerUrl,

    /// <summary>It shows the code to approve.</summary>
    AwaitingAuthorization,

    /// <summary>It shows the settings.</summary>
    Settings,
}

/// <summary>A pinned widget. Change it only through <see cref="PinnedWidgets"/>.</summary>
public sealed class PinnedWidget
{
    internal PinnedWidget(HostWidget host)
    {
        Id = host.Id;
        DefinitionId = host.DefinitionId;
        Size = host.Size;
        IsActive = host.IsActive;
    }

    /// <summary>The host's id of the widget.</summary>
    public string Id { get; }

    /// <summary>The id of its definition in the package manifest.</summary>
    public string DefinitionId { get; }

    /// <summary>"small", "medium" or "large".</summary>
    public string Size { get; internal set; }

    /// <summary>Whether it is on screen.</summary>
    public bool IsActive { get; internal set; }

    /// <summary>What the host keeps for the widget, sent back with each card.</summary>
    public string? CustomState { get; internal set; }

    /// <summary>The setup or settings card it shows.</summary>
    public WidgetSetup Setup { get; set; }

    /// <summary>The address a failed connection was asked for.</summary>
    public string? SetupApiUrl { get; set; }

    /// <summary>Why that connection failed.</summary>
    public string? SetupError { get; set; }

    /// <summary>When its card was sent, or null when this process did not send it and the host has not said.</summary>
    internal DateTimeOffset? DrawnAt { get; set; }
}

/// <summary>
/// The widgets that are pinned now. The host keeps them pinned while it starts and ends the provider process at any
/// time, and tells a new process only of those it calls about. So the first question asked here reads the others from
/// the host.
/// </summary>
/// <param name="readHost">
/// Reads the pinned widgets from the host, or returns null when that fails; the next question then reads again. It
/// runs on the thread pool, never on a thread the host calls on, since the host may wait for its call to return.
/// </param>
/// <param name="time">The clock that ages the cards.</param>
public sealed class PinnedWidgets(Func<IReadOnlyList<HostWidgetInfo>?> readHost, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PinnedWidget> _widgets = [];

    // What the host said by id alone before its list was merged. The list can have been read before that.
    private readonly HashSet<string> _removedEarly = [];
    private readonly HashSet<string> _deactivatedEarly = [];
    private Task<bool>? _recovery;
    private bool _recovered;

    /// <summary>Adds a widget the person has just pinned. It has no card yet, so none that could be old.</summary>
    public void Created(HostWidget host)
    {
        lock (_gate)
        {
            _widgets.Remove(host.Id);
            var widget = Known(host);
            widget.IsActive = true;
            widget.DrawnAt = time.GetUtcNow();
        }
    }

    /// <summary>Takes the size of a widget the host calls about, and adds it when it is not known.</summary>
    public void Seen(HostWidget host)
    {
        lock (_gate)
            Known(host);
    }

    /// <summary><see cref="Seen"/>, for a widget that comes on screen.</summary>
    public void Activated(HostWidget host)
    {
        lock (_gate)
            Known(host).IsActive = true;
    }

    /// <summary>Marks a widget that left the screen.</summary>
    public void Deactivated(string id)
    {
        lock (_gate)
        {
            if (_widgets.TryGetValue(id, out var widget))
                widget.IsActive = false;
            else if (!_recovered)
                _deactivatedEarly.Add(id);
        }
    }

    /// <summary>
    /// Forgets a widget the person removed. True when no other is pinned; false also when the host could not say.
    /// </summary>
    public async Task<bool> RemoveAsync(string id)
    {
        lock (_gate)
        {
            _widgets.Remove(id);
            if (!_recovered)
                _removedEarly.Add(id);
        }

        var recovered = await RecoverAsync();
        lock (_gate)
            return recovered && _widgets.Count == 0;
    }

    /// <summary>Changes the setup of a widget, if it is pinned.</summary>
    public async Task ChangeAsync(string id, Action<PinnedWidget> change)
    {
        await RecoverAsync();
        lock (_gate)
        {
            if (_widgets.TryGetValue(id, out var widget))
                change(widget);
        }
    }

    /// <summary>The widget with this id, or null when it is not pinned.</summary>
    public async Task<PinnedWidget?> FindAsync(string id)
    {
        await RecoverAsync();
        lock (_gate)
            return _widgets.GetValueOrDefault(id);
    }

    /// <summary>The widgets on screen that show their data.</summary>
    public async Task<IReadOnlyList<PinnedWidget>> ShowingDataAsync()
    {
        await RecoverAsync();
        lock (_gate)
            return [.. _widgets.Values.Where(w => w.IsActive && w.Setup == WidgetSetup.None)];
    }

    /// <summary>Notes that a card was sent to the widget now.</summary>
    public void Drawn(PinnedWidget widget)
    {
        lock (_gate)
            widget.DrawnAt = time.GetUtcNow();
    }

    /// <summary>
    /// Whether the widget still shows a card that is stale (<see cref="TimeAgoHelper.IsStaleMilliseconds"/>), or one
    /// of unknown age.
    /// </summary>
    public bool ShowsOldCard(PinnedWidget widget)
    {
        lock (_gate)
        {
            return widget.DrawnAt is not { } drawnAt
                || TimeAgoHelper.IsStaleMilliseconds((long)(time.GetUtcNow() - drawnAt).TotalMilliseconds);
        }
    }

    private PinnedWidget Known(HostWidget host)
    {
        _removedEarly.Remove(host.Id);
        _deactivatedEarly.Remove(host.Id);
        if (_widgets.TryGetValue(host.Id, out var widget))
            widget.Size = host.Size;
        else
            _widgets[host.Id] = widget = new PinnedWidget(host);
        return widget;
    }

    private Task<bool> RecoverAsync()
    {
        lock (_gate)
        {
            if (_recovered)
                return Task.FromResult(true);
            if (_recovery is null or { IsCompleted: true })
                _recovery = Task.Run(Recover);
            return _recovery;
        }
    }

    private bool Recover()
    {
        if (readHost() is not { } pinned)
            return false;

        lock (_gate)
        {
            foreach (var info in pinned)
            {
                if (_removedEarly.Contains(info.Widget.Id))
                    continue;

                if (!_widgets.TryGetValue(info.Widget.Id, out var widget))
                {
                    _widgets[info.Widget.Id] = widget = new PinnedWidget(info.Widget);
                    widget.IsActive &= !_deactivatedEarly.Contains(info.Widget.Id);
                }

                widget.DrawnAt ??= info.DrawnAt;
                widget.CustomState ??= info.CustomState;
            }

            _recovered = true;
            _removedEarly.Clear();
            _deactivatedEarly.Clear();
        }

        return true;
    }
}
