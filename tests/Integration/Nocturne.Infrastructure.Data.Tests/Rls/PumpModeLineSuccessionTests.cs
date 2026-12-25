using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The loop modes are one line of pump-mode states and a suspension is a line alone
/// (<see cref="PumpModeLines"/>), so the store ends an open loop mode at the next one, whatever its state,
/// and never at a suspension.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class PumpModeLineSuccessionTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Ahead = Now.AddDays(1);

    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public PumpModeLineSuccessionTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task AManualSpan_EndsAnOpenAutomaticSpanAtItsStart()
    {
        await UpsertAsync(Mode("auto", PumpModeState.Automatic, Now, null));
        await UpsertAsync(Mode("manual", PumpModeState.Manual, Now.AddHours(1), null));

        var automatic = await ReadAsync("auto");
        automatic.EndTimestamp.Should().Be(Now.AddHours(1));
        automatic.SupersededById.Should().Be((await ReadAsync("manual")).Id);
    }

    [Fact]
    public async Task ASuspension_LeavesAnOpenAutomaticSpanOpen()
    {
        await UpsertAsync(Mode("auto", PumpModeState.Automatic, Now, null));
        await UpsertAsync(Mode("suspended", PumpModeState.Suspended, Now.AddHours(1), null));

        var automatic = await ReadAsync("auto");
        automatic.EndTimestamp.Should().BeNull();
        automatic.SupersededById.Should().BeNull();
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("SuSpEnDeD")]
    public async Task ASuspensionInAnotherCase_LeavesAnOpenAutomaticSpanOpen(string state)
    {
        await UpsertAsync(Mode("auto", PumpModeState.Automatic, Now, null));
        await UpsertAsync(Mode("suspended", state, Now.AddHours(1), null));

        (await ReadAsync("auto")).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task ASuspensionInOneCase_EndsAnOpenSuspensionInAnother()
    {
        await UpsertAsync(Mode("first", "suspended", Now, null));
        await UpsertAsync(Mode("second", "SUSPENDED", Now.AddHours(1), null));

        var first = await ReadAsync("first");
        first.EndTimestamp.Should().Be(Now.AddHours(1));
        first.SupersededById.Should().Be((await ReadAsync("second")).Id);
    }

    /// <summary>PostgreSQL reads each line's query (<see cref="PumpModeLines.On"/>) as the rule reads a state.</summary>
    [Fact]
    public async Task EachLinesQuery_ReadsTheStatesOfThatLine_InAnyCase()
    {
        string?[] states = ["Suspended", "suspended", "SuSpEnDeD", "Automatic", "manual", "Unknown", "", null];
        for (var i = 0; i < states.Length; i++)
            await UpsertAsync(Mode($"span-{i}", states[i], Now.AddHours(i), Now.AddHours(i)));

        await using var read = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        foreach (var line in Enum.GetValues<PumpModeLine>())
        {
            var stored = await read.StateSpans.AsNoTracking()
                .Where(s => s.LegacyId != null && s.LegacyId.StartsWith("span-"))
                .Where(StateSpanSuccession.OnLine(line))
                .Select(s => s.LegacyId)
                .ToListAsync();
            stored.Should().BeEquivalentTo(
                Enumerable.Range(0, states.Length).Where(i => PumpModeLines.Of(states[i]) == line).Select(i => $"span-{i}"));
        }
    }

    /// <summary>
    /// The suspension folds' own queries read a suspension in any case: one cut short by a suspension dated a
    /// day ahead is found, and the refold window reaches back to its start.
    /// </summary>
    [Fact]
    public async Task TheSuspensionFoldsQueries_ReadASuspensionInAnotherCase()
    {
        var now = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        await UpsertAsync(Mode(PumpSuspensionSpanKeys.DeviceEventPrefix + "real", "suspended", now.AddHours(-1), null));
        await UpsertAsync(Mode(PumpSuspensionSpanKeys.DeviceEventPrefix + "ahead", "SUSPENDED", now.AddDays(1), null));
        await using var scope = _provider.CreateAsyncScope();
        var repository = Repository(scope);

        var cutShort = await repository.GetFirstCutShortPumpSuspensionAsync(TimeSpan.FromHours(1));

        cutShort!.Id.Should().Be((await ReadAsync(PumpSuspensionSpanKeys.DeviceEventPrefix + "real")).Id);
        (await repository.GetPumpModeWindowStartAsync(now, PumpFoldSpans.SuspensionsAndLoopModes)).Should().Be(now.AddHours(-1));
    }

    /// <summary>
    /// A Manual span dated a day ahead ends the real Automatic span at its start. Once it ends at its own
    /// start it ends nothing, so the store releases Automatic.
    /// </summary>
    [Fact]
    public async Task AnAheadManualSpanEndedAtItsOwnStart_ReopensTheAutomaticSpanItEnded()
    {
        await UpsertAsync(Mode("auto", PumpModeState.Automatic, Now, null));
        await UpsertAsync(Mode("manual-ahead", PumpModeState.Manual, Ahead, null));
        (await ReadAsync("auto")).EndTimestamp.Should().Be(Ahead);

        await UpdateAsync(Mode("manual-ahead", PumpModeState.Manual, Ahead, Ahead));

        var reopened = await ReadAsync("auto");
        reopened.EndTimestamp.Should().BeNull();
        reopened.SupersededById.Should().BeNull();
    }

    private static StateSpan Mode(string originalId, PumpModeState state, DateTime start, DateTime? end) =>
        Mode(originalId, state.ToString(), start, end);

    private static StateSpan Mode(string originalId, string? state, DateTime start, DateTime? end) => new()
    {
        Id = originalId,
        OriginalId = originalId,
        Source = "pump",
        Category = StateSpanCategory.PumpMode,
        State = state,
        StartTimestamp = start,
        EndTimestamp = end,
    };

    private async Task UpsertAsync(StateSpan span)
    {
        await using var scope = _provider.CreateAsyncScope();
        await Repository(scope).BulkUpsertAsync([span], WriteOrigin.Live);
    }

    private async Task UpdateAsync(params StateSpan[] spans)
    {
        await using var scope = _provider.CreateAsyncScope();
        (await Repository(scope).UpdateStateSpansAsync(spans, WriteOrigin.Live)).Should().NotContainNulls();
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
