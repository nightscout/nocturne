using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A pump suspension is cut by another source's suspension, which the pump's resume then ends. Deleting
/// that span releases the suspension, which ends at the resume rather than reopening.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class PumpModeRemovedSupersederReleaseTests : IAsyncLifetime
{
    /// <summary>After every span the tenant is seeded with, so none of those is a successor.</summary>
    private static readonly DateTime Noon = DateTime.UtcNow.Date.AddDays(1).AddHours(12);
    private const string Pump = "pump";
    private const string Treatment = "pump-suspended-tx:x";

    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public PumpModeRemovedSupersederReleaseTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task DeletingASupersederTheResumeEnded_EndsTheSuspensionAtTheResume()
    {
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension(Treatment, 20, null));
        (await ReadAsync(Pump)).EndTimestamp.Should().Be(Noon.AddMinutes(20));
        await UpdateAsync(Suspension(Treatment, 20, 30));

        await DeleteAsync(Treatment);

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(Noon.AddMinutes(30));
        released.SupersededById.Should().BeNull();
    }

    /// <summary>The end the release gave is not a supersession end, so the restored span leaves it alone.</summary>
    [Fact]
    public async Task RestoringTheSuperseder_LeavesTheSuspensionEndedAtTheResume()
    {
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension(Treatment, 20, null));
        await UpdateAsync(Suspension(Treatment, 20, 30));
        var superseder = (await ReadAsync(Treatment)).Id;
        await DeleteAsync(Treatment);

        await using (var scope = _provider.CreateAsyncScope())
            await Repository(scope).RestoreAsync(superseder, WriteOrigin.Live);

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(Noon.AddMinutes(30));
        released.SupersededById.Should().BeNull();
        var restored = await ReadAsync(Treatment);
        restored.StartTimestamp.Should().Be(Noon.AddMinutes(20));
        restored.EndTimestamp.Should().Be(Noon.AddMinutes(30));
    }

    [Fact]
    public async Task DeletingAnOpenSuperseder_ReopensTheSuspension()
    {
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension(Treatment, 20, null));

        await DeleteAsync(Treatment);

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().BeNull();
        released.SupersededById.Should().BeNull();
    }

    /// <summary>The superseder's end is the one its own successor gave it, which also follows the suspension.</summary>
    [Fact]
    public async Task DeletingASupersederItsSuccessorEnded_EndsTheSuspensionAtThatSuccessor()
    {
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension("later", 60, null));
        await UpsertAsync(Suspension(Treatment, 20, null));
        (await ReadAsync(Treatment)).EndTimestamp.Should().Be(Noon.AddMinutes(60));

        await DeleteAsync(Treatment);

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(Noon.AddMinutes(60));
        released.SupersededById.Should().Be((await ReadAsync("later")).Id);
    }

    [Fact]
    public async Task DeletingASupersederWithItsOwnEnd_EndsTheSuspensionAtASuccessorThatStartsBeforeThatEnd()
    {
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension(Treatment, 20, null));
        await UpdateAsync(Suspension(Treatment, 20, 30));
        await UpsertAsync(Suspension("later", 25, 40));

        await DeleteAsync(Treatment);

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(Noon.AddMinutes(25));
        released.SupersededById.Should().Be((await ReadAsync("later")).Id);
    }

    /// <summary>An override's end is its own duration, which says nothing of the override it cut.</summary>
    [Fact]
    public async Task DeletingAnOverrideWithItsOwnEnd_ReopensTheOverrideItCut()
    {
        await UpsertAsync(Override("first", 0, null));
        await UpsertAsync(Override("second", 20, 30));
        (await ReadAsync("first")).EndTimestamp.Should().Be(Noon.AddMinutes(20));

        await DeleteAsync("second");

        var released = await ReadAsync("first");
        released.EndTimestamp.Should().BeNull();
        released.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// Two spans of one source, the later ending the earlier, removed together: the suspension ends where
    /// the later one ended of its own accord, or reopens when the later one is open.
    /// </summary>
    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 30)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task RemovingASupersederWithTheSpanThatEndedIt_EndsTheSuspensionAtTheLatersOwnEnd(
        bool purge, int? secondEnd)
    {
        const string source = DataSources.DemoService;
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension("first", 20, null, source));
        await UpsertAsync(Suspension("second", 25, null, source));
        (await ReadAsync("first")).EndTimestamp.Should().Be(Noon.AddMinutes(25));
        if (secondEnd is { } end)
            await UpdateAsync(Suspension("second", 25, end, source));

        if (purge)
        {
            await using var scope = _provider.CreateAsyncScope();
            await DemoPurge(scope).PurgeAsync(CancellationToken.None);
        }
        else
        {
            await using var db = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
            (await SoftDeleteSourceAsync(db, source)).Should().Be(2);
        }

        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(secondEnd is { } ended ? Noon.AddMinutes(ended) : null);
        released.SupersededById.Should().BeNull();
    }

    /// <summary>
    /// A run of spans of one source, each ended by the next, removed together: the chain from the first to the
    /// last is read by one statement however long it is, and the suspension ends where the last one ended
    /// of its own accord.
    /// </summary>
    [Theory]
    [InlineData(50)]
    [InlineData(120)]
    public async Task RemovingARunOfConsecutiveSpans_ReadsTheChainInOneStatement(int run)
    {
        const string source = DataSources.DemoService;
        await UpsertAsync(Suspension(Pump, 0, null));
        for (var i = 0; i < run; i++)
            await UpsertAsync(Suspension($"link-{i}", 20 + i, null, source));
        var lastEnd = 20 + run + 10;
        await UpdateAsync(Suspension($"link-{run - 1}", 20 + run - 1, lastEnd, source));

        var recorder = new StatementRecorder();
        await using (var ctx = TestContexts.Context(_fx.AppConnectionString, _tenant, [recorder]))
            (await SoftDeleteSourceAsync(ctx, source)).Should().Be(run);

        recorder.Statements.Count(s => s.Contains("WITH RECURSIVE", StringComparison.Ordinal)).Should().Be(1);
        recorder.Statements.Should().HaveCountLessThan(run, "no read is made once per removed link");
        var released = await ReadAsync(Pump);
        released.EndTimestamp.Should().Be(Noon.AddMinutes(lastEnd));
        released.SupersededById.Should().BeNull();
    }

    private static Task<int> SoftDeleteSourceAsync(NocturneDbContext db, string source) =>
        db.AuditedSoftDeleteAsync(db.StateSpans.Where(s => s.Source == source), auditContext: null, $"data_source={source}");

    private sealed class StatementRecorder : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>The sample-data re-seed purges its source and writes the same span again, which cuts the suspension as before.</summary>
    [Fact]
    public async Task AReseedWritingTheSameSpanAgain_CutsTheSuspensionAgain()
    {
        const string seeder = "seeder";
        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension("seeded", 20, 30, seeder));
        (await ReadAsync(Pump)).EndTimestamp.Should().Be(Noon.AddMinutes(20));

        await using (var scope = _provider.CreateAsyncScope())
            await Repository(scope).ReplaceBySourceAsync(seeder, [Suspension("seeded", 20, 30, seeder)], WriteOrigin.Live);

        var cut = await ReadAsync(Pump);
        cut.EndTimestamp.Should().Be(Noon.AddMinutes(20));
        cut.SupersededById.Should().Be((await ReadAsync("seeded")).Id);
    }

    /// <summary>
    /// The rebuild resets a fold's span and replays its records, the treatment opening the span and the
    /// pump's resume ending it, through the writes the folds make. A suspension no fold owns is left as it was.
    /// </summary>
    [Fact]
    public async Task TheRebuildsResetAndReplay_LeaveTheSuspensionItCutAsItWas()
    {
        await using (var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant))
        {
            seed.DeviceEvents.Add(new DeviceEventEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = Noon.AddMinutes(20),
                EventType = nameof(DeviceEventType.PumpSuspend),
                CorrelationId = Guid.NewGuid(),
                LegacyId = "x",
            });
            await seed.SaveChangesAsync();
        }

        await UpsertAsync(Suspension(Pump, 0, null));
        await UpsertAsync(Suspension(Treatment, 20, null));
        await UpdateAsync(Suspension(Treatment, 20, 30));
        var before = await ReadAsync(Pump);
        before.EndTimestamp.Should().Be(Noon.AddMinutes(20));
        before.SupersededById.Should().Be((await ReadAsync(Treatment)).Id);

        await using (var scope = _provider.CreateAsyncScope())
            (await Repository(scope).ResetPumpModeSpansAsync(Noon, WriteOrigin.Live)).Should().Be(1);
        var reopened = Suspension(Treatment, 20, null);
        reopened.Id = null;
        await UpsertAsync(reopened);
        await UpdateAsync(Suspension(Treatment, 20, 30));

        var refolded = await ReadAsync(Treatment);
        refolded.EndTimestamp.Should().Be(Noon.AddMinutes(30));
        var after = await ReadAsync(Pump);
        after.EndTimestamp.Should().Be(Noon.AddMinutes(20));
        after.SupersededById.Should().Be(refolded.Id);
    }

    private static StateSpan Suspension(string originalId, int startMinute, int? endMinute, string? source = null) =>
        Span(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), originalId, startMinute, endMinute, source);

    private static StateSpan Override(string originalId, int startMinute, int? endMinute) =>
        Span(StateSpanCategory.Override, "Custom", originalId, startMinute, endMinute);

    private static StateSpan Span(
        StateSpanCategory category, string state, string originalId, int startMinute, int? endMinute,
        string? source = null) => new()
    {
        Id = originalId,
        OriginalId = originalId,
        Source = source ?? originalId,
        Category = category,
        State = state,
        StartTimestamp = Noon.AddMinutes(startMinute),
        EndTimestamp = endMinute is { } end ? Noon.AddMinutes(end) : null,
    };

    private async Task UpsertAsync(StateSpan span)
    {
        await using var scope = _provider.CreateAsyncScope();
        await Repository(scope).BulkUpsertAsync([span], WriteOrigin.Live);
    }

    private async Task UpdateAsync(StateSpan span)
    {
        await using var scope = _provider.CreateAsyncScope();
        (await Repository(scope).UpdateStateSpansAsync([span], WriteOrigin.Live)).Should().NotContainNulls();
    }

    private async Task DeleteAsync(string originalId)
    {
        await using var scope = _provider.CreateAsyncScope();
        (await Repository(scope).DeleteStateSpanAsync(originalId, WriteOrigin.Live)).Should().NotBeEmpty();
    }

    private DemoDataPurgeRepository DemoPurge(AsyncServiceScope scope)
    {
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return new DemoDataPurgeRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(),
            TimeProvider.System,
            Mock.Of<IServiceScopeFactory>(),
            Mock.Of<IStatusOverrideKeeper>());
    }

    private StateSpanRepository Repository(AsyncServiceScope scope)
    {
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return new StateSpanRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<StateSpanRepository>.Instance);
    }

    private async Task<StateSpanEntity> ReadAsync(string originalId)
    {
        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        return await read.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == originalId);
    }
}
