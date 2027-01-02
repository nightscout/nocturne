using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Services.V4;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// How stored activations are settled when some are written, moved or deleted. A batch the store takes only in part
/// settles its family as if the refused ones were never sent.
/// </summary>
public class ProfileActivationWriterBatchTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly NocturneDbContext _context = TestDbContextFactory.CreateInMemoryContext();
    private readonly ProfileActivationRepository _repository;
    private readonly ProfileActivationWriter _writer;

    public ProfileActivationWriterBatchTests()
    {
        _context.TenantId = TestTenantCache.DefaultTenantId;
        _repository = ProfileActivationTestDeps.Repository(_context);
        _writer = ProfileActivationTestDeps.Writer(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ARefusedSwitchLeavesTheActivationBeforeItRunningUntilTheNextOneTheStoreTook()
    {
        var running = await _repository.CreateAsync(Requested("Base", T0), WriteOrigin.Live);
        var refused = Requested("Sick", T0.AddHours(1));
        var taken = Requested("Sport", T0.AddHours(2));

        await _writer.WriteBatchAsync([new(refused, null), new(taken, null)], StoreRefusing(refused), CancellationToken.None);

        (await ReadAsync(running.Id)).EndTimestamp.Should().Be(T0.AddHours(2), "the refused switch never started");
        (await ReadAsync(taken.Id)).EndTimestamp.Should().BeNull();
        (await _context.ProfileActivations.CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task ARefusedReportedSwitchLeavesTheOneBeforeItTheEndItWasSentWith(int? sentEndHour)
    {
        var sentEnd = sentEndHour is { } hour ? T0.AddHours(hour) : (DateTime?)null;
        var taken = Effective("Weekday", T0);
        taken.EndTimestamp = sentEnd;
        var refused = Effective("Weekend", T0.AddHours(2));

        await _writer.WriteBatchAsync([new(taken, null), new(refused, null)], StoreRefusing(refused), CancellationToken.None);

        (await ReadAsync(taken.Id)).EndTimestamp.Should().Be(sentEnd);
        taken.EndTimestamp.Should().Be(sentEnd, "the caller reads the activation it passed");
    }

    [Fact]
    public async Task ARefusedReportedSwitchBetweenTwoTheStoreTookEndsNeither()
    {
        var first = Effective("Weekday", T0);
        var refused = Effective("Sick", T0.AddHours(1));
        var last = Effective("Weekend", T0.AddHours(2));

        await _writer.WriteBatchAsync(
            [new(first, null), new(refused, null), new(last, null)], StoreRefusing(refused), CancellationToken.None);

        (await ReadAsync(first.Id)).EndTimestamp.Should().Be(T0.AddHours(2));
        (await ReadAsync(last.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task AnEffectiveSwitchConfirmingARefusedRequestConfirmsNothing()
    {
        var running = await _repository.CreateAsync(Requested("Base", T0), WriteOrigin.Live);
        var refused = Requested("Sport", T0.AddHours(1));
        var effective = Requested("Sport", T0.AddHours(1).AddMinutes(1));
        effective.Phase = ProfileActivationPhase.Effective;

        await _writer.WriteBatchAsync([new(refused, null), new(effective, null)], StoreRefusing(refused), CancellationToken.None);

        (await ReadAsync(effective.Id)).RequestedActivationId.Should().BeNull("the request it would confirm was never stored");
        (await ReadAsync(running.Id)).EndTimestamp.Should().BeNull("only a request ends the request before it");
    }

    [Fact]
    public async Task AnEffectiveSwitchConfirmingARequestInTheSameBatchIsLinkedOnceBothAreStored()
    {
        var requested = Requested("Sport", T0.AddHours(1));
        var effective = Requested("Sport", T0.AddHours(1).AddMinutes(1));
        effective.Phase = ProfileActivationPhase.Effective;
        var linkWhenStored = (Guid?)null;

        await _writer.WriteBatchAsync([new(requested, null), new(effective, null)], async batch =>
        {
            linkWhenStored = batch.Single(a => a.Id == effective.Id).RequestedActivationId;
            return await StoreRefusing(null)(batch);
        }, CancellationToken.None);

        linkWhenStored.Should().BeNull("a row is never stored naming one the same write may refuse");
        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(requested.Id);
    }

    [Fact]
    public async Task ASwitchAnOverlappingWriteStoredFirstIsSettledUnderTheIdItHas()
    {
        var running = await _repository.CreateAsync(Requested("Base", T0), WriteOrigin.Live);
        var overtaken = Requested("Sport", T0.AddHours(1));
        var effective = Requested("Sport", T0.AddHours(1).AddMinutes(1));
        effective.Phase = ProfileActivationPhase.Effective;
        var first = Guid.Empty;

        await _writer.WriteBatchAsync([new(overtaken, null), new(effective, null)], async batch =>
        {
            var row = await _repository.CreateAsync(Requested("Sport", T0.AddHours(1)), WriteOrigin.Live);
            first = row.Id;
            return [row, await _repository.CreateAsync(batch[1], WriteOrigin.Live)];
        }, CancellationToken.None);

        (await ReadAsync(running.Id)).EndTimestamp.Should().Be(T0.AddHours(1));
        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(first);
        overtaken.Id.Should().Be(first, "the caller reads the activation it passed");
        (await _context.ProfileActivations.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task AStoredActivationWhoseReplacementIsRefusedIsStillEndedByASwitchTheStoreTook()
    {
        var stored = await _repository.CreateAsync(Requested("Base", T0), WriteOrigin.Live);
        var replacement = Requested("Base", T0);
        replacement.Id = stored.Id;
        replacement.LegacyId = stored.LegacyId;
        replacement.Percentage = 120;
        var taken = Requested("Sport", T0.AddHours(2));

        await _writer.WriteBatchAsync([new(replacement, stored), new(taken, null)], StoreRefusing(replacement), CancellationToken.None);

        var row = await ReadAsync(stored.Id);
        row.Percentage.Should().Be(100, "its replacement was refused");
        row.EndTimestamp.Should().Be(T0.AddHours(2), "the switch the store took ends the row as read");
    }

    [Fact]
    public async Task APermanentSwitchRewrittenAsTemporaryLetsTheSwitchBeforeItRunOnAfterItEnds()
    {
        var (before, rewritten, after) = await StoreThreeAsync(durationMs: null);
        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(1));

        await RewriteAsync(rewritten, durationMs: 1_800_000);

        (await ReadAsync(rewritten.Id)).EndTimestamp.Should().Be(T0.AddHours(1).AddMinutes(30));
        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(3), "it runs again from where the temporary switch ends until the next permanent one");
        (await ReadAsync(after.Id)).EndTimestamp.Should().BeNull();
        (await _context.ProfileActivations.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task ATemporarySwitchRewrittenAsPermanentEndsTheSwitchBeforeItAtItsStart()
    {
        var (before, rewritten, after) = await StoreThreeAsync(durationMs: 1_800_000);
        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(3));

        await RewriteAsync(rewritten, durationMs: null);

        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(1));
        (await ReadAsync(rewritten.Id)).EndTimestamp.Should().Be(T0.AddHours(3));
        (await ReadAsync(after.Id)).EndTimestamp.Should().BeNull();
        (await _context.ProfileActivations.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task ASwitchShortenedInPlaceReresolvesTheRatesInTheTimeItGaveUp()
    {
        var reresolver = new Mock<ITempBasalRateReresolver>();
        var writer = ProfileActivationTestDeps.Writer(_repository, reresolver.Object);
        var stored = Requested("Sick", T0);
        stored.RequestedDurationMs = 3_600_000;
        await writer.WriteBatchAsync([new(stored, null)], StoreRefusing(null), CancellationToken.None);
        reresolver.Invocations.Clear();
        var shortened = Requested("Sick", T0);
        shortened.Id = stored.Id;
        shortened.RequestedDurationMs = 1_800_000;

        await writer.WriteBatchAsync([new(shortened, await ReadAsync(stored.Id))], StoreRefusing(null), CancellationToken.None);

        var gaveUp = T0.AddMinutes(45);
        reresolver.Verify(r => r.AfterActivationsChangedAsync(
            It.Is<IReadOnlyCollection<(DateTime Start, DateTime? End)>>(spans =>
                spans.Any(s => s.Start <= gaveUp && s.End >= gaveUp)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task<(ProfileActivation Before, ProfileActivation Middle, ProfileActivation After)> StoreThreeAsync(long? durationMs)
    {
        var before = Requested("Weekday", T0);
        var middle = Requested("Sick", T0.AddHours(1));
        middle.RequestedDurationMs = durationMs;
        var after = Requested("Weekend", T0.AddHours(3));
        await _writer.WriteBatchAsync([new(before, null), new(middle, null), new(after, null)], StoreRefusing(null), CancellationToken.None);
        return (before, middle, after);
    }

    private async Task RewriteAsync(ProfileActivation stored, long? durationMs)
    {
        var replacement = Requested(stored.BaseProfileName!, stored.StartTimestamp);
        replacement.Id = stored.Id;
        replacement.LegacyId = stored.LegacyId;
        replacement.RequestedDurationMs = durationMs;
        await _writer.WriteBatchAsync([new(replacement, await ReadAsync(stored.Id))], StoreRefusing(null), CancellationToken.None);
    }

    private Func<IReadOnlyList<ProfileActivation>, Task<IReadOnlyList<ProfileActivation?>>> StoreRefusing(ProfileActivation? refused) =>
        async batch =>
        {
            var taken = batch.Where(a => a.Id != refused?.Id).ToList();
            var written = (await _repository.BulkUpsertAsync(taken, WriteOrigin.Live)).ToDictionary(a => a.Id);
            return [.. batch.Select(a => written.GetValueOrDefault(a.Id))];
        };

    private async Task<ProfileActivation> ReadAsync(Guid id) =>
        (await _repository.GetByIdAsync(id))!;

    private static ProfileActivation Requested(string profile, DateTime start) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = start,
        Phase = ProfileActivationPhase.Requested,
        BaseProfileName = profile,
        Percentage = 100,
        EnteredBy = "careportal",
        LegacyId = $"{profile}-{start:HHmm}",
    };

    [Fact]
    public async Task DeletingTheLaterOfTwoReportedSwitches_LetsTheOneBeforeItRunAgain()
    {
        var before = await StoreAsync(Effective("Weekday", T0));
        var deleted = await StoreAsync(Effective("Weekend", T0.AddHours(2)));
        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(2));

        await RemoveAsync(deleted);

        (await ReadAsync(before.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DeletingSeveralSwitchesAtOnce_LetsTheOneBeforeThemRunAgain()
    {
        var before = await StoreAsync(Requested("Weekday", T0));
        var second = await StoreAsync(Requested("Weekend", T0.AddHours(2)));
        var third = await StoreAsync(Requested("Holiday", T0.AddHours(4)));

        await RemoveAsync(second, third);

        (await ReadAsync(before.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task DeletingASwitch_ReresolvesTheRatesInItsTime()
    {
        var deleted = Requested("Sick", T0);
        deleted.RequestedDurationMs = 3_600_000;
        await StoreAsync(deleted);
        var reresolver = new Mock<ITempBasalRateReresolver>();
        await _repository.DeleteAsync(deleted.Id, WriteOrigin.Live);

        await ProfileActivationTestDeps.Writer(_repository, reresolver.Object).ResettleAfterRemovalAsync([deleted.Id], CancellationToken.None);

        reresolver.Verify(r => r.AfterActivationsChangedAsync(
            It.Is<IReadOnlyCollection<(DateTime Start, DateTime? End)>>(spans => spans.Single().Start == T0 && spans.Single().End == T0.AddHours(1)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AReportedSwitchMovedLater_LetsTheOneBeforeItRunUntilThen()
    {
        var before = await StoreAsync(Effective("Weekday", T0));
        var stored = await StoreAsync(Effective("Weekend", T0.AddHours(2)));
        var moved = Effective("Weekend", T0.AddHours(4));
        (moved.Id, moved.LegacyId) = (stored.Id, stored.LegacyId);

        await _writer.WriteBatchAsync([new(moved, await ReadAsync(stored.Id))], StoreRefusing(null), CancellationToken.None);

        (await ReadAsync(before.Id)).EndTimestamp.Should().Be(T0.AddHours(4));
        (await ReadAsync(stored.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task ARequestStoredBeforeTheSwitchOfItsMoment_IsTheOneItConfirms()
    {
        var requested = await StoreAsync(Requested("Sport", T0));

        var effective = await StoreAsync(Effective("Sport", T0));

        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(requested.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestThatArrivesAfterTheSwitchOfItsMoment_IsTheOneItConfirms(bool oneBatch)
    {
        var effective = Effective("Sport", T0);
        var requested = Requested("Sport", T0);

        if (oneBatch)
            await _writer.WriteBatchAsync([new(effective, null), new(requested, null)], StoreRefusing(null), CancellationToken.None);
        else
        {
            await StoreAsync(effective);
            await StoreAsync(requested);
        }

        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(requested.Id);
        (await ReadAsync(effective.Id)).EndTimestamp.Should().BeNull();
        (await ReadAsync(requested.Id)).EndTimestamp.Should().Be(T0, "as when the request is stored first");
    }

    [Fact]
    public async Task ARequestForAnotherProfileAtTheMomentOfASwitch_IsNotTheOneItConfirms()
    {
        var effective = await StoreAsync(Effective("Sport", T0));
        var requested = await StoreAsync(Requested("Sick", T0));

        (await ReadAsync(effective.Id)).RequestedActivationId.Should().BeNull();
        (await ReadAsync(requested.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task TheOlderOfTwoRequestsOfOneMoment_SentAgain_LeavesTheSwitchTheNewerOneItConfirms()
    {
        var older = await StoreAsync(WithId(1, Requested("Sick", T0)));
        var newer = await StoreAsync(WithId(2, Requested("Sport", T0)));
        var effective = await StoreAsync(Effective("Sport", T0));

        await RewriteAsync(older, durationMs: null);

        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(newer.Id);
        (await ReadAsync(older.Id)).EndTimestamp.Should().BeNull("a request of the same moment does not end it");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task ARequestSentAgain_KeepsTheEndOfTheSwitchThatConfirmsItPastATemporaryOne(int temporaryStartsAtMinute)
    {
        var permanent = await StoreAsync(WithId(1, Requested("Sport", T0)));
        var temporary = WithId(2, Requested("Sick", T0.AddMinutes(temporaryStartsAtMinute)));
        temporary.RequestedDurationMs = 1_800_000;
        await StoreAsync(temporary);
        var effective = await StoreAsync(Effective("Sport", T0.AddHours(1)));
        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(permanent.Id);

        await RewriteAsync(permanent, durationMs: null);

        (await ReadAsync(permanent.Id)).EndTimestamp.Should().Be(T0.AddHours(1));
        (await ReadAsync(effective.Id)).RequestedActivationId.Should().Be(permanent.Id);
    }

    /// <summary>Requests of one moment settle in the order of their ids.</summary>
    private static ProfileActivation WithId(int order, ProfileActivation activation)
    {
        activation.Id = new Guid($"00000000-0000-7000-8000-{order:D12}");
        return activation;
    }

    private static ProfileActivation Effective(string profile, DateTime start)
    {
        var activation = Requested(profile, start);
        activation.Phase = ProfileActivationPhase.Effective;
        activation.LegacyId = $"effective-{activation.LegacyId}";
        return activation;
    }

    private async Task<ProfileActivation> StoreAsync(ProfileActivation activation)
    {
        await _writer.WriteBatchAsync([new(activation, null)], StoreRefusing(null), CancellationToken.None);
        return await ReadAsync(activation.Id);
    }

    private async Task RemoveAsync(params ProfileActivation[] removed)
    {
        foreach (var activation in removed)
            await _repository.DeleteAsync(activation.Id, WriteOrigin.Live);
        await _writer.ResettleAfterRemovalAsync([.. removed.Select(r => r.Id)], CancellationToken.None);
    }
}
