using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary><see cref="BulkRestoreResult{T}.Hidden"/>: which restored records a read does not show.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class RestoredHiddenCopyTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Pump = DataSources.MyLifeConnector;
    private const string OtherPump = DataSources.AndroidAps;
    private const string ThirdPump = DataSources.Trio;
    private const string Relay = DataSources.TidepoolConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly BolusRepository _boluses;

    public RestoredHiddenCopyTests()
    {
        var contexts = _db.CreateContext(TenantId).AsFactory();
        _boluses = new BolusRepository(
            contexts, DeduplicationModules.Linker(contexts), new TestAuditActor(), NullLogger<BolusRepository>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private async Task<Guid> StoreAsync(string source, double insulin = 2) =>
        (await _boluses.CreateAsync(
            new Bolus { Timestamp = At, Insulin = insulin, DataSource = source, LegacyId = $"{source}-{insulin}" },
            WriteOrigin.Live)).Id;

    private Task DeleteAloneAsync(string source, double insulin = 2) =>
        _boluses.DeleteFromSourceAsync(source, [$"{source}-{insulin}"], WriteOrigin.Live);

    private async Task<IReadOnlyList<Guid>> ShownAsync() =>
        [.. (await _boluses.GetAsync(At.AddDays(-1), At.AddDays(1), null, null, 100, 0, true)).Select(b => b.Id)];

    [Fact]
    public async Task A_copy_restored_behind_the_live_record_is_named_and_one_that_shows_is_not()
    {
        var shown = await StoreAsync(Pump);
        var copy = await StoreAsync(OtherPump);
        var single = await StoreAsync(Pump, insulin: 7);
        await DeleteAloneAsync(OtherPump);
        await DeleteAloneAsync(Pump, insulin: 7);

        var restore = await _boluses.BulkRestoreAsync([copy, single], WriteOrigin.Live);

        restore.Restored.Select(b => b.Id).Should().BeEquivalentTo([copy, single]);
        restore.Hidden.Should().Equal(copy);
        (await ShownAsync()).Should().BeEquivalentTo([shown, single]);
    }

    [Fact]
    public async Task A_record_that_takes_its_place_back_from_a_live_copy_is_not_named()
    {
        await StoreAsync(Relay);
        var own = await StoreAsync(Pump);
        await DeleteAloneAsync(Pump);

        var restore = await _boluses.BulkRestoreAsync([own], WriteOrigin.Live);

        restore.Hidden.Should().BeEmpty();
        (await ShownAsync()).Should().Equal(own);
    }

    [Fact]
    public async Task A_copy_whose_restore_brings_the_shown_record_back_is_not_named()
    {
        var first = await StoreAsync(Pump);
        var copy = await StoreAsync(OtherPump);
        await _boluses.DeleteAsync(first, WriteOrigin.Live);
        (await ShownAsync()).Should().BeEmpty();

        var restore = await _boluses.BulkRestoreAsync([copy], WriteOrigin.Live);

        restore.Restored.Select(b => b.Id).Should().Equal(copy);
        restore.Hidden.Should().BeEmpty();
        (await ShownAsync()).Should().Equal(first);
    }

    [Fact]
    public async Task A_copy_whose_restore_makes_another_live_copy_show_is_not_named()
    {
        var first = await StoreAsync(Pump);
        var second = await StoreAsync(OtherPump);
        var third = await StoreAsync(ThirdPump);
        await DeleteAloneAsync(ThirdPump);
        await using (var db = _db.CreateContext(TenantId))
            await db.Boluses.Where(b => b.Id == first).ExecuteUpdateAsync(set => set.SetProperty(b => b.DeletedAt, At));
        (await ShownAsync()).Should().BeEmpty();

        var restore = await _boluses.BulkRestoreAsync([third], WriteOrigin.Live);

        restore.Hidden.Should().BeEmpty();
        (await ShownAsync()).Should().Equal(second);
    }

    [Fact]
    public async Task A_span_restored_behind_the_live_span_is_named()
    {
        var contexts = _db.CreateContext(TenantId).AsFactory();
        var spans = new StateSpanRepository(
            contexts, DeduplicationModules.Linker(contexts), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
        var shown = await spans.UpsertStateSpanAsync(Span(Pump), WriteOrigin.Live);
        var copy = await spans.UpsertStateSpanAsync(Span(OtherPump), WriteOrigin.Live);
        await using (var db = _db.CreateContext(TenantId))
            await db.StateSpans.Where(s => s.LegacyId == copy.OriginalId)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.DeletedAt, At));
        Guid id;
        await using (var db = _db.CreateContext(TenantId))
            id = await db.StateSpans.IgnoreQueryFilters().Where(s => s.LegacyId == copy.OriginalId).Select(s => s.Id).SingleAsync();

        var restore = await spans.BulkRestoreAsync([id], WriteOrigin.Live);

        restore.Restored.Should().ContainSingle();
        restore.Hidden.Should().Equal(id);
        shown.Should().NotBeNull();

        static StateSpan Span(string source) => new()
        {
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartTimestamp = At,
            EndTimestamp = At.AddHours(1),
            Source = source,
            OriginalId = $"{source}-span",
        };
    }
}
