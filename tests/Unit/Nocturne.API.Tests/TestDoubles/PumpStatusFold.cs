using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// A store of its own that folds pump statuses as they arrive, for a test of what a reader makes of the pump-mode spans
/// they leave.
/// </summary>
internal sealed class PumpStatusFold : IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;
    private readonly DeviceStatusDecomposer _decomposer;

    public PumpStatusFold()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001")).WithClock(_clock);
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext { IsSystem = true };
        _spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance);
        _decomposer = DeviceStatusDecomposerDoubles.Stored(
            contexts, audit, stateSpans: new StateSpanService(_spans, NullLogger<StateSpanService>.Instance), time: _clock);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    /// <summary>Folds <paramref name="statuses"/>, one upload.</summary>
    /// <returns>The pump-mode spans then stored, by start.</returns>
    public async Task<StateSpan[]> UploadAsync(DateTime arrives, params DeviceStatus[] statuses)
    {
        _clock.AdjustTime(new DateTimeOffset(arrives));
        await _decomposer.DecomposeBatchAsync([.. statuses], null, WriteOrigin.Live);
        return [.. await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false)];
    }

    /// <summary>
    /// A status that says whether the pump is suspended, or, given null, does not say. Its pump reads
    /// <paramref name="clock"/> when one is given.
    /// </summary>
    public static DeviceStatus Status(DateTime sent, bool? suspended, DateTime? clock = null) => new()
    {
        Id = $"openaps://pump-{sent.Ticks}",
        Mills = new DateTimeOffset(sent).ToUnixTimeMilliseconds(),
        Device = "openaps://pump",
        Pump = new PumpStatus { Clock = clock?.ToString("o"), Status = new PumpStatusDetails { Suspended = suspended } },
    };
}
