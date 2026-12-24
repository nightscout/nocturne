using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>The temporary targets the Treatment Log lists, over the stored spans.</summary>
[Trait("Category", "Unit")]
public sealed class TemporaryTargetRunsReadTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    private readonly NocturneDbContext _context;
    private readonly StateSpanService _service;

    public TemporaryTargetRunsReadTests()
    {
        _context = _db.CreateContext();
        _service = new StateSpanService(
            new StateSpanRepository(
                _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<StateSpanRepository>.Instance),
            NullLogger<StateSpanService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private static DateTime At(int minutes) => T0.AddMinutes(minutes);

    private Task StoreAsync(string id, int start, int? end, TemporaryTargetState state = TemporaryTargetState.Active) =>
        _service.UpsertStateSpanAsync(new StateSpan
        {
            OriginalId = id,
            Category = StateSpanCategory.TemporaryTarget,
            State = state.ToString(),
            StartTimestamp = At(start),
            EndTimestamp = end is { } at ? At(at) : null,
            Source = "aaps",
        }, WriteOrigin.Live);

    private async Task<IEnumerable<(string?, DateTime?)>> RanAsync(int from, int to, int limit = 100) =>
        (await _service.GetTemporaryTargetRunsAsync(At(from), At(to), limit)).Select(s => (s.OriginalId, s.EndTimestamp));

    [Fact]
    public async Task ATargetReplacedBeforeTheRange_IsNotListed_ThoughItsPlannedEndIsInIt()
    {
        await StoreAsync("a", 0, 360);
        await StoreAsync("b", 60, 90);

        (await RanAsync(120, 600)).Should().BeEmpty();
    }

    [Fact]
    public async Task ATargetCanceledBeforeTheRange_IsNotListed_AlsoOnceALaterTargetFollowedTheCancel()
    {
        await StoreAsync("a", 0, 360);
        await StoreAsync("cancel", 30, null, TemporaryTargetState.Cancelled);
        await StoreAsync("b", 60, 90);

        (await RanAsync(120, 600)).Should().BeEmpty();
    }

    [Fact]
    public async Task ATargetEndsWhereALaterOneStarts_AlsoPastTheRange_AndCancelsAreLeftOut()
    {
        await StoreAsync("a", 0, 360);
        await StoreAsync("cancel", 10, null, TemporaryTargetState.Cancelled);
        await StoreAsync("b", 20, 400);
        await StoreAsync("c", 100, 200);

        (await RanAsync(-10, 50)).Should().Equal(("b", At(100)), ("a", At(10)));
        (await RanAsync(-10, 50, limit: 1)).Should().Equal(("b", At(100)));
    }
}
