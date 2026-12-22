using CommunityToolkit.Mvvm.ComponentModel;
using Nocturne.Core.Models.Widget;
using Nocturne.Desktop.Tray.Extensions;
using Nocturne.Widget.Contracts.Live;
using TimeAgoHelper = Nocturne.Widget.Contracts.Helpers.TimeAgoHelper;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>
/// Observable glucose state that drives the tray icon and flyout UI: the current reading and the
/// readings of the chart, both from the last summary read.
/// </summary>
public sealed partial class GlucoseStateService : ObservableObject, IDisposable
{
    [ObservableProperty]
    public partial V4GlucoseReading? CurrentReading { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsStale { get; set; }

    private readonly object _lock = new();
    private IReadOnlyList<V4GlucoseReading> _history = [];
    private Timer? _staleTimer;

    /// <summary>Raised on the thread that made the change, which for staleness is a timer's.</summary>
    public event Action? StateChanged;

    public GlucoseStateService()
    {
        _staleTimer = new Timer(CheckStaleness, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Shows a summary that was read for <paramref name="hours"/> hours.</summary>
    public void Apply(V4SummaryResponse summary, int hours)
    {
        lock (_lock)
        {
            _history = GlucoseHistory.Merge(_history, summary, hours);
        }

        CurrentReading = summary.Current;
        IsStale = summary.Current is { } current && TimeAgoHelper.IsStale(current.GetTimestamp());
        StateChanged?.Invoke();
    }

    /// <summary>Forgets every reading, when they are no longer those of the person signed in.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _history = [];
        }

        CurrentReading = null;
        IsStale = false;
        StateChanged?.Invoke();
    }

    public IReadOnlyList<V4GlucoseReading> GetReadingsForChart(int hours)
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-hours).ToUnixTimeMilliseconds();
        lock (_lock)
        {
            return _history.Where(r => r.Mills >= cutoff).ToList();
        }
    }

    private void CheckStaleness(object? state)
    {
        if (CurrentReading is { } current)
        {
            var wasStale = IsStale;
            IsStale = TimeAgoHelper.IsStale(current.GetTimestamp());

            if (IsStale != wasStale)
            {
                StateChanged?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        _staleTimer?.Dispose();
        _staleTimer = null;
    }
}
