using FluentAssertions;
using Moq;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// What moving, deleting, re-sending or late arrival of a profile switch does to the switches around it: a
/// switch left with a wrong end hands its time to another profile, and with it another basal rate.
/// </summary>
public sealed class ProfileActivationWriterNeighbourTests : IDisposable
{
    private static readonly DateTime Midnight = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string Mum = "mum";
    private const ProfileActivationPhase Requested = ProfileActivationPhase.Requested;
    private const ProfileActivationPhase Effective = ProfileActivationPhase.Effective;

    private readonly NocturneDbContext _context = TestDbContextFactory.CreateInMemoryContext();
    private readonly ProfileActivationRepository _repository;
    private readonly Mock<ITempBasalRateReresolver> _rates = new();
    private readonly ProfileActivationWriter _writer;

    public ProfileActivationWriterNeighbourTests()
    {
        _context.TenantId = TestTenantCache.DefaultTenantId;
        _repository = ProfileActivationTestDeps.Repository(_context);
        _writer = new ProfileActivationWriter(_repository, _rates.Object);
    }

    public void Dispose() => _context.Dispose();

    [Theory]
    [InlineData(Requested)]
    [InlineData(Effective)]
    public async Task ASwitchMovedLater_GivesTheTimeItLeftBackToTheOneItEnded(ProfileActivationPhase phase)
    {
        var before = await WriteAsync(Switch("Day", 8, phase));
        var moved = await WriteAsync(Switch("Night", 10, phase));
        (await EndOfAsync(before)).Should().Be(At(10));

        await RewriteAsync(moved, s => s.StartTimestamp = At(13));

        (await EndOfAsync(before)).Should().Be(At(13));
        (await EndOfAsync(moved)).Should().BeNull();
    }

    [Fact]
    public async Task ASwitchMovedEarlier_IsNotEndedByWhereItWas()
    {
        var moved = await WriteAsync(Switch("Day", 10));

        await RewriteAsync(moved, s => s.StartTimestamp = At(8));

        (await EndOfAsync(moved)).Should().BeNull();
    }

    [Fact]
    public async Task ATemporarySwitchThatArrivesLate_EndsWhereTheNextTemporaryOneStarted()
    {
        var next = await WriteAsync(Switch("Sport", 9, minutes: 30));

        var late = await WriteAsync(Switch("Sick", 8, minutes: 120));

        (await EndOfAsync(late)).Should().Be(At(9));
        (await EndOfAsync(next)).Should().Be(At(9.5));
    }

    [Theory]
    [InlineData(Requested)]
    [InlineData(Effective)]
    public async Task SwitchesDeletedTogether_LetTheOneBeforeThemRunAgain(ProfileActivationPhase phase)
    {
        var before = await WriteAsync(Switch("Day", 8, phase));
        var second = await WriteAsync(Switch("Night", 10, phase));
        var third = await WriteAsync(Switch("Sport", 20, phase));
        var lengthsRead = new List<(DateTime Start, DateTime? End)>();
        _rates.Setup(r => r.AfterActivationsChangedAsync(
                It.IsAny<IReadOnlyCollection<(DateTime Start, DateTime? End)>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<(DateTime Start, DateTime? End)>, CancellationToken>((spans, _) => lengthsRead.AddRange(spans));

        await DeleteAsync(second, third);

        (await EndOfAsync(before)).Should().BeNull();
        lengthsRead.Should().BeEquivalentTo(
            new[] { (At(10), (DateTime?)At(20)), (At(20), null) },
            "a percent temp basal in that time was read off the deleted switches");
    }

    [Fact]
    public async Task AConnectorsReportedEnd_StandsWhenAnUnrelatedProgramMoves()
    {
        var moved = await WriteAsync(Program("Night", 6));
        var ended = await WriteAsync(Program("Day", 8, end: At(10)));

        await RewriteAsync(moved, s => s.StartTimestamp = At(7));

        (await EndOfAsync(ended)).Should().Be(At(10), "its settings named no program from then on");
        (await EndOfAsync(moved)).Should().Be(At(8));
    }

    [Theory]
    [InlineData("dad", Requested)]
    [InlineData(Mum, Effective)]
    public async Task ASwitchThatChangesItsSourceOrPhase_FreesTheOneItEnded(string enteredBy, ProfileActivationPhase phase)
    {
        var before = await WriteAsync(Switch("Day", 7));
        var changed = await WriteAsync(Switch("Night", 9));
        (await EndOfAsync(before)).Should().Be(At(9));

        await RewriteAsync(changed, s => (s.EnteredBy, s.Phase) = (enteredBy, phase));

        (await EndOfAsync(before)).Should().BeNull();
    }

    [Fact]
    public async Task WhenTheRequestAnEffectiveSwitchConfirmsIsDeleted_ItConfirmsTheOneBefore()
    {
        var permanent = await WriteAsync(Switch("Day", 7));
        var temporary = await WriteAsync(Switch("Day", 8, minutes: 60));
        var effective = await WriteAsync(Switch("Day", 8.5, Effective));
        (await ConfirmsAsync(effective)).Should().Be(temporary);

        await DeleteAsync(temporary);

        (await ConfirmsAsync(effective)).Should().Be(permanent);
        (await EndOfAsync(permanent)).Should().Be(At(8.5));
    }

    [Fact]
    public async Task ARequestSentAgain_KeepsTheEndItsConfirmationGaveIt_AndLeavesLaterConfirmationsAlone()
    {
        var first = await WriteAsync(Switch("Day", 8));
        var confirmsFirst = await WriteAsync(Switch("Day", 8.5, Effective));
        var second = await WriteAsync(Switch("Sick", 10));
        var confirmsSecond = await WriteAsync(Switch("Sick", 10.5, Effective));
        await WriteAsync(Switch("Day", 12));

        await RewriteAsync(first, _ => { });

        (await EndOfAsync(first)).Should().Be(At(8.5));
        (await ConfirmsAsync(confirmsFirst)).Should().Be(first);
        (await ConfirmsAsync(confirmsSecond)).Should().Be(second);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(30, true)]
    public async Task ALateRequestForAnotherProfile_TakesTheConfirmation_UnlessItRanOutBefore(int? minutes, bool keeps)
    {
        var request = await WriteAsync(Switch("Day", 8));
        var effective = await WriteAsync(Switch("Day", 10, Effective));

        await WriteAsync(Switch("Sick", 9, minutes: minutes));

        (await ConfirmsAsync(effective)).Should().Be(keeps ? request : null);
    }

    [Fact]
    public async Task ARequestWithATimeShift_IsNotConfirmedByAnEffectiveSwitchWithoutOne()
    {
        var request = Switch("Day", 8);
        request.TimeshiftMs = 7_200_000;
        var shifted = await WriteAsync(request);

        var effective = await WriteAsync(Switch("Day", 8.5, Effective));

        (await ConfirmsAsync(effective)).Should().BeNull();
        (await EndOfAsync(shifted)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEffectiveSwitchStoredBeforeItsRequest_IsLinkedWhenTheRequestArrives(bool sentAgain)
    {
        var effective = Switch("Day", 8.5, Effective);
        var request = Switch("Day", 8);
        if (sentAgain)
        {
            var stored = await WriteAsync(effective);
            await WriteBatchAsync(
                new(request, null), new(Copy(await ReadAsync(stored)), await ReadAsync(stored)));
            effective = await ReadAsync(stored);
        }
        else
        {
            effective.Id = request.Id = Guid.Empty;
            await WriteBatchAsync(new(effective, null), new(request, null));
        }

        (await ConfirmsAsync(effective.Id)).Should().Be(request.Id).And.NotBe(Guid.Empty);
        (await EndOfAsync(request.Id)).Should().Be(At(8.5));
    }

    private static DateTime At(double hour) => Midnight.AddHours(hour);

    private static ProfileActivation Switch(
        string profile, double hour, ProfileActivationPhase phase = Requested, int? minutes = null) => new()
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = At(hour),
            Phase = phase,
            BaseProfileName = profile,
            Percentage = 100,
            RequestedDurationMs = minutes * 60_000L,
            EnteredBy = Mum,
            LegacyId = $"{profile}-{hour}-{phase}",
        };

    private static ProfileActivation Program(string profile, double hour, DateTime? end = null)
    {
        var program = Switch(profile, hour, Effective);
        (program.DataSource, program.EnteredBy, program.EndTimestamp) = ("test-connector", null, end);
        return program;
    }

    private static ProfileActivation Copy(ProfileActivation stored) => new()
    {
        Id = stored.Id,
        StartTimestamp = stored.StartTimestamp,
        Phase = stored.Phase,
        BaseProfileName = stored.BaseProfileName,
        Percentage = stored.Percentage,
        RequestedDurationMs = stored.RequestedDurationMs,
        DataSource = stored.DataSource,
        EnteredBy = stored.EnteredBy,
        LegacyId = stored.LegacyId,
    };

    private async Task<Guid> WriteAsync(ProfileActivation activation)
    {
        await WriteBatchAsync(new ProfileActivationWrite(activation, null));
        return activation.Id;
    }

    private async Task RewriteAsync(Guid id, Action<ProfileActivation> change)
    {
        var stored = await ReadAsync(id);
        var written = Copy(stored);
        change(written);
        await WriteBatchAsync(new ProfileActivationWrite(written, stored));
    }

    private Task WriteBatchAsync(params ProfileActivationWrite[] writes) =>
        _writer.WriteBatchAsync(writes, async batch =>
        {
            var written = (await _repository.BulkUpsertAsync(batch, WriteOrigin.Live)).ToDictionary(a => a.Id);
            return [.. batch.Select(a => written.GetValueOrDefault(a.Id))];
        }, CancellationToken.None);

    private async Task DeleteAsync(params Guid[] ids)
    {
        foreach (var id in ids)
            await _repository.DeleteAsync(id, WriteOrigin.Live);
        await _writer.ResettleAfterRemovalAsync(ids, CancellationToken.None);
    }

    private async Task<ProfileActivation> ReadAsync(Guid id) => (await _repository.GetByIdAsync(id))!;

    private async Task<DateTime?> EndOfAsync(Guid id) => (await ReadAsync(id)).EndTimestamp;

    private async Task<Guid?> ConfirmsAsync(Guid id) => (await ReadAsync(id)).RequestedActivationId;
}
