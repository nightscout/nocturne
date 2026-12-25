using System.Globalization;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;

namespace Nocturne.Connectors.GlookoXt.Tests.Services;

internal sealed class FakeGlookoXtDataClient : IGlookoXtDataClient, IGlookoXtSession
{
    public List<GlookoXtRecord> Records { get; set; } = [];

    /// <summary>Records whose time does not read, which each window hands back.</summary>
    public List<GlookoXtRecord> Unreadable { get; set; } = [];

    public List<(DateTime From, DateTime To)> Windows { get; } = [];
    public List<(DateOnly From, DateOnly To)> ExportWindows { get; } = [];
    public GlookoXtExport Export { get; set; } = new();
    public GlookoXtAccount? Account { get; set; }
    public int Connections { get; private set; }
    public bool Disposed { get; private set; }
    public Exception? ConnectFailure { get; set; }
    public Exception? ExportFailure { get; set; }

    /// <summary>Called before a window is answered; what it throws is how that read fails.</summary>
    public Action<DateTime, DateTime>? OnRead { get; set; }

    public Task<IGlookoXtSession> ConnectAsync(string serverUrl, string token, CancellationToken ct)
    {
        Connections++;
        if (ConnectFailure is not null) throw ConnectFailure;
        return Task.FromResult<IGlookoXtSession>(this);
    }

    public Task<IReadOnlyList<GlookoXtRecord>> GetCollectedDataAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        Windows.Add((fromUtc, toUtc));
        OnRead?.Invoke(fromUtc, toUtc);

        // The server does not say on which side of a border it cuts, so this one hands back a day too much.
        IReadOnlyList<GlookoXtRecord> inWindow = Records
            .Where(r => DateTime.Parse(r.RecordedAt!, null, DateTimeStyles.AdjustToUniversal) is var at
                        && at >= fromUtc.AddDays(-1) && at <= toUtc.AddDays(1))
            .Concat(Unreadable)
            .ToList();
        return Task.FromResult(inWindow);
    }

    public Task<IReadOnlyList<GlookoXtProduct>> GetProductsAsync(string productType, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GlookoXtProduct>>(productType == "pump" ? [new GlookoXtProduct { Id = 97, Name = "Ypsomed YpsoPump" }] : []);

    public Task<GlookoXtExport> ExportRecordsAsync(DateOnly firstDay, DateOnly lastDay, string? accountZone, CancellationToken ct)
    {
        ExportWindows.Add((firstDay, lastDay));
        if (ExportFailure is not null) throw ExportFailure;
        return Task.FromResult(new GlookoXtExport
        {
            Rows = [.. Export.Rows.Where(r => DateOnly.FromDateTime(r.TimestampUtc) >= firstDay && DateOnly.FromDateTime(r.TimestampUtc) <= lastDay)],
        });
    }

    public Task<GlookoXtAccount?> GetAccountAsync(CancellationToken ct) => Task.FromResult(Account);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
