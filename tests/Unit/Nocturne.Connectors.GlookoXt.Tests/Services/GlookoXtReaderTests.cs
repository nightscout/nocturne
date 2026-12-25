using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.GlookoXt.Tests.Services;

public class GlookoXtReaderTests
{
    [Fact]
    public async Task Read_OpensOneSession_ReadsRecordsWeekly_AndTheExportFortnightly()
    {
        var client = new FakeGlookoXtDataClient();
        var reader = new GlookoXtReader(client, NullLogger.Instance, TimeProvider.System);
        var to = DateTime.UtcNow; var from = to.AddDays(-20);

        var fetched = await reader.ReadAsync("jwt", from, to, [SyncDataType.Glucose, SyncDataType.StateSpans], (_, _) => Task.CompletedTask, CancellationToken.None);

        client.Connections.Should().Be(1);
        client.Windows.Should().HaveCount(3, "twenty days a week at a time");
        client.ExportWindows.Should().HaveCount(2, "twenty-two padded days a fortnight at a time");
        client.Disposed.Should().BeTrue();
        fetched.Exports.Should().HaveCount(2);
    }

    [Fact]
    public async Task Read_NarrowedToRecordTypes_SkipsTheExport()
    {
        var client = new FakeGlookoXtDataClient();
        var reader = new GlookoXtReader(client, NullLogger.Instance, TimeProvider.System);

        await reader.ReadAsync("jwt", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, [SyncDataType.Glucose, SyncDataType.Boluses], (_, _) => Task.CompletedTask, CancellationToken.None);

        client.ExportWindows.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_DedupesARecordTwoWindowsBothReturned()
    {
        var client = new FakeGlookoXtDataClient();
        var at = DateTime.UtcNow.AddDays(-7);
        client.Records = [new GlookoXtRecord { Id = 9, RecordedAt = at.ToString("O"), Carbs = 12 }];
        var reader = new GlookoXtReader(client, NullLogger.Instance, TimeProvider.System);
        var now = DateTime.UtcNow;

        var fetched = await reader.ReadAsync("jwt", now.AddDays(-14), now, [SyncDataType.CarbIntake], (_, _) => Task.CompletedTask, CancellationToken.None);

        client.Windows.Should().HaveCount(2);
        fetched.Records.Should().ContainSingle();
    }

    [Fact]
    public async Task Read_WhenTheServerRefusesTheToken_Throws()
    {
        var client = new FakeGlookoXtDataClient { ConnectFailure = new GlookoXtSessionException(ConnectorSyncReason.SignInReconnectRequired, "refused") };
        var reader = new GlookoXtReader(client, NullLogger.Instance, TimeProvider.System);

        var act = () => reader.ReadAsync("jwt", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, [SyncDataType.Glucose], (_, _) => Task.CompletedTask, CancellationToken.None);

        await act.Should().ThrowAsync<GlookoXtSessionException>();
    }
}

internal sealed class FakeGlookoXtDataClient : IGlookoXtDataClient, IGlookoXtSession
{
    public List<GlookoXtRecord> Records { get; set; } = [];
    public List<(DateTime From, DateTime To)> Windows { get; } = [];
    public List<(DateOnly From, DateOnly To)> ExportWindows { get; } = [];
    public GlookoXtExport Export { get; set; } = new();
    public GlookoXtAccount? Account { get; set; }
    public int Connections { get; private set; }
    public bool Disposed { get; private set; }
    public Exception? ConnectFailure { get; set; }
    public Exception? ReadFailure { get; set; }

    public Task<IGlookoXtSession> ConnectAsync(string serverUrl, string token, CancellationToken ct)
    {
        Connections++;
        if (ConnectFailure is not null) throw ConnectFailure;
        return Task.FromResult<IGlookoXtSession>(this);
    }

    public Task<IReadOnlyList<GlookoXtRecord>> GetCollectedDataAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        Windows.Add((fromUtc, toUtc));
        if (ReadFailure is not null) throw ReadFailure;
        IReadOnlyList<GlookoXtRecord> inWindow = Records
            .Where(r => DateTime.Parse(r.RecordedAt!, null, System.Globalization.DateTimeStyles.AdjustToUniversal) is var at
                        && at >= fromUtc.AddDays(-1) && at <= toUtc.AddDays(1))
            .ToList();
        return Task.FromResult(inWindow);
    }

    public Task<IReadOnlyList<GlookoXtProduct>> GetProductsAsync(string productType, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GlookoXtProduct>>(productType == "pump" ? [new GlookoXtProduct { Id = 97, Name = "Ypsomed YpsoPump" }] : []);

    public Task<GlookoXtExport> ExportRecordsAsync(DateOnly firstDay, DateOnly lastDay, string? accountZone, CancellationToken ct)
    {
        ExportWindows.Add((firstDay, lastDay));
        return Task.FromResult(Export);
    }

    public Task<GlookoXtAccount?> GetAccountAsync(CancellationToken ct) => Task.FromResult(Account);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
