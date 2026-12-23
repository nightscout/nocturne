using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="StateSpanRepository.GetStateSpansKeyedOrEndingAsync"/> where the store is not PostgreSQL, which
/// picks the spans out of every candidate as the recursive statement does.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanRepositoryKeyedOrEndingTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Start = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;

    public StateSpanRepositoryKeyedOrEndingTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _spans = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new SystemAuditContext(),
            NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AskedForNothing_ReadsNothing()
    {
        await SeedAheadChainAsync();

        (await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [], [])).Should().BeEmpty();
    }

    [Fact]
    public async Task AskedOnlyForKeys_ReadsOnlyTheKeyedSpans()
    {
        await SeedAheadChainAsync();

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, ["ahead-3"], [], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-3"]);
    }

    [Fact]
    public async Task PastTheClamp_AWriterItDoesNotLimitReadsTheSameSpans()
    {
        await SeedAheadChainAsync();

        var keyed = await _spans.GetStateSpansKeyedOrEndingPastClampAsync(StateSpanCategory.PumpMode, ["ahead-3"], [], []);
        var around = await _spans.GetStateSpansAroundPastClampAsync(StateSpanCategory.PumpMode, At(0), At(160), [], 0);

        keyed.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-3"]);
        around.Should().NotBeEmpty().And.BeEquivalentTo(
            await _spans.GetStateSpansAroundAsync(StateSpanCategory.PumpMode, At(0), At(160), [], 0));
    }

    /// <summary>
    /// Asked for ends, the read takes the spans ending there that start no earlier than the first end, then the
    /// spans the store ended where one of those starts, back to the first end: one that starts at it, and none
    /// before it.
    /// </summary>
    [Fact]
    public async Task AskedForEnds_FollowsTheChainTheStoreEndedBackToTheFirstEnd()
    {
        await SeedAheadChainAsync();
        await _spans.BulkUpsertAsync(
        [
            new StateSpan
            {
                Category = StateSpanCategory.TemporaryTarget,
                State = "Custom",
                StartTimestamp = At(120),
                EndTimestamp = At(160),
                OriginalId = "other-category",
            },
        ], WriteOrigin.Live);

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, ["real"], [At(120), At(160)], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["real", "ahead-1", "ahead-2"]);
    }

    /// <summary>
    /// Asked for the first suspension after each time, the read finds it in any case, ended or open, strictly
    /// after the time, and nothing after a time no suspension follows.
    /// </summary>
    [Fact]
    public async Task AskedForTheFirstSuspensionAfterEachTime_ReadsOnlyThat()
    {
        for (var i = 0; i < 12; i++)
            await _spans.BulkUpsertAsync([Mode($"mode-{i}", i % 2 == 0 ? "Automatic" : "Manual", At(5 + 10 * i), At(15 + 10 * i))], WriteOrigin.Live);
        await _spans.BulkUpsertAsync(
        [
            Mode("before", "Suspended", At(-20), At(-10)),
            Mode("ended", "suspended", At(150), At(160)),
            Mode("later", "Suspended", At(170), At(180)),
            Mode("open", "Suspended", At(300)),
        ], WriteOrigin.Live);

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(
            StateSpanCategory.PumpMode, [], [], [At(0), At(170), At(400)]);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ended", "open"]);
    }

    [Fact]
    public async Task AskedOnlyForEnds_ReadsTheSpansEndingThereAndTheirChain()
    {
        await SeedAheadChainAsync();

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [At(120), At(160)], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-1", "ahead-2"]);
    }

    /// <summary>
    /// Asked for the first suspension after the time one starts, the read also takes that one when the store
    /// ended it where the first after starts.
    /// </summary>
    [Fact]
    public async Task AskedForTheFirstSuspensionAfterOneStarts_ReadsTheOneTheStoreEndedThere()
    {
        await _spans.BulkUpsertAsync([Mode("first", "Suspended", At(100))], WriteOrigin.Live);
        await _spans.BulkUpsertAsync([Mode("next", "Suspended", At(120))], WriteOrigin.Live);

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [], [At(100)]);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["first", "next"]);
    }

    [Fact]
    public async Task OfSuspensionsThatStartTogether_ReadsTheLowerIdFirst()
    {
        await _spans.BulkUpsertAsync([Mode("a", "Suspended", At(30), At(40)), Mode("b", "Suspended", At(30), At(40))], WriteOrigin.Live);
        var lower = (await _context.StateSpans.AsNoTracking().ToListAsync()).MinBy(s => s.Id)!.LegacyId;

        var read = await _spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [], [At(0)]);

        read.Should().ContainSingle().Which.OriginalId.Should().Be(lower);
    }

    private static DateTime At(int minute) => Start.AddMinutes(minute);

    /// <summary>A real Automatic span, then four spans dated ahead that the store ends each at the next one's start.</summary>
    private async Task SeedAheadChainAsync()
    {
        await _spans.BulkUpsertAsync([Mode("real", "Automatic", At(0))], WriteOrigin.Live);
        for (var i = 0; i < 4; i++)
            await _spans.BulkUpsertAsync([Mode($"ahead-{i}", i % 2 == 0 ? "Manual" : "Automatic", At(100 + 20 * i))], WriteOrigin.Live);
    }

    private static StateSpan Mode(string originalId, string state, DateTime start, DateTime? end = null) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = state,
        StartTimestamp = start,
        EndTimestamp = end,
        OriginalId = originalId,
    };
}
