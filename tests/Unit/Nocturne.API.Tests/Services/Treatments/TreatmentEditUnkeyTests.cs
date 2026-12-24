using FluentAssertions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// What <see cref="ITreatmentStore.EditAsync"/> takes back when the write it ran does not store the edit.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentEditUnkeyTests
{
    private static readonly DateTime At = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITempBasalRepository> _tempBasalRepo = new();
    private readonly Mock<INoteRepository> _noteRepo = new();
    private readonly Mock<IBolusRepository> _bolusRepo = new();
    private readonly Mock<ICarbIntakeRepository> _carbRepo = new();
    private readonly Mock<IV4ToLegacyProjectionService> _projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
    private readonly ListLogger<TreatmentReadService> _logs = new();
    private readonly List<(string? LegacyId, CancellationToken Token)> _updates = [];
    private readonly TreatmentReadService _service;
    private TempBasal _row;

    public TreatmentEditUnkeyTests()
    {
        _row = Copy(new TempBasal
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = At,
            EndTimestamp = At.AddMinutes(30),
            Rate = 1.2,
            App = "Trio",
        });

        var tempBasals = _tempBasalRepo.As<ILegacyKeyedRepository<TempBasal>>();
        tempBasals
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Copy(_row));
        tempBasals
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Copy(_row));
        tempBasals
            .Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, TempBasal model, WriteOrigin _, CancellationToken ct) =>
            {
                _updates.Add((model.LegacyId, ct));
                _row = Copy(model);
                return model;
            });

        _service = new TreatmentReadService(
            _projection.Object,
            Mock.Of<ITreatmentDecomposer>(),
            TestLegacyRepositories.Of(
                tempBasals: _tempBasalRepo.Object,
                boluses: _bolusRepo.Object,
                carbIntakes: _carbRepo.Object,
                notes: _noteRepo.Object),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            _logs);
    }

    private static TempBasal Copy(TempBasal row) => new()
    {
        Id = row.Id,
        StartTimestamp = row.StartTimestamp,
        EndTimestamp = row.EndTimestamp,
        Rate = row.Rate,
        App = row.App,
        LegacyId = row.LegacyId,
    };

    private string WireId => MongoObjectId.FromGuid(_row.Id);

    private Task<Treatment?> EditAsync(Func<Treatment, CancellationToken, Task<TreatmentEdit>> write, CancellationToken ct = default) =>
        _service.EditAsync(WireId, write, ct: ct);

    [Fact]
    public async Task A_write_that_throws_takes_the_key_back()
    {
        var failure = new InvalidOperationException("the decompose failed");

        var act = () => EditAsync((_, _) => throw failure);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _row.LegacyId.Should().BeNull();
        _updates.Select(u => u.LegacyId).Should().Equal(WireId, null);
    }

    [Fact]
    public async Task A_write_that_does_not_apply_the_edit_takes_the_key_back()
    {
        await EditAsync((stored, _) => Task.FromResult(new TreatmentEdit(stored, Applied: false)));

        _row.LegacyId.Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_write_takes_the_key_back_whatever_the_callers_token()
    {
        using var cancelled = new CancellationTokenSource();

        var act = () => EditAsync((_, _) =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        }, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _row.LegacyId.Should().BeNull();
        _updates[^1].Token.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task A_write_that_applies_the_edit_keeps_the_key()
    {
        var served = await EditAsync((stored, _) => Task.FromResult(new TreatmentEdit(stored)));

        served!.Id.Should().Be(WireId);
        _row.LegacyId.Should().Be(WireId);
        _updates.Should().ContainSingle();
    }

    [Fact]
    public async Task A_row_that_held_a_legacy_id_keeps_it_and_is_not_written_again()
    {
        _row.LegacyId = "loop-1";

        var act = () => EditAsync((_, _) => throw new InvalidOperationException());

        await act.Should().ThrowAsync<InvalidOperationException>();
        _row.LegacyId.Should().Be("loop-1");
        _updates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_undo_does_not_hide_the_failure_that_ended_the_edit()
    {
        var failure = new InvalidOperationException("the decompose failed");
        _tempBasalRepo.As<ILegacyKeyedRepository<TempBasal>>()
            .Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.Is<TempBasal>(t => t.LegacyId == null), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("the undo timed out"));

        var act = () => EditAsync((_, _) => throw failure);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _logs.Entries.Should().ContainSingle(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)
            .Which.Exception.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task The_undo_keeps_what_the_failed_edit_wrote_to_the_row()
    {
        var act = () => EditAsync((_, _) =>
        {
            _row.Rate = 9;
            throw new InvalidOperationException();
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        _row.Rate.Should().Be(9);
        _row.LegacyId.Should().BeNull();
    }

    [Fact]
    public async Task The_undo_leaves_a_row_the_edit_gave_another_legacy_id()
    {
        var act = () => EditAsync((_, _) =>
        {
            _row.LegacyId = "loop-1";
            throw new InvalidOperationException();
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        _row.LegacyId.Should().Be("loop-1");
        _updates.Should().ContainSingle();
    }

    [Fact]
    public async Task The_undo_keeps_the_key_when_the_failed_write_stored_a_note_under_it()
    {
        var act = () => EditAsync((_, _) =>
        {
            _noteRepo.As<ILegacyKeyedRepository<Note>>()
                .Setup(r => r.GetByLegacyIdAsync(WireId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Note { Id = Guid.CreateVersion7(), LegacyId = WireId });
            throw new InvalidOperationException();
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        _row.LegacyId.Should().Be(WireId);
        _updates.Should().ContainSingle();
    }

    [Fact]
    public async Task The_undo_keeps_the_key_when_what_else_holds_it_cannot_be_read()
    {
        var failure = new InvalidOperationException("the decompose failed");
        var act = () => EditAsync((_, _) =>
        {
            _noteRepo.As<ILegacyKeyedRepository<Note>>()
                .Setup(r => r.GetByLegacyIdAsync(WireId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("the notes could not be read"));
            throw failure;
        });

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _row.LegacyId.Should().Be(WireId);
    }

    [Fact]
    public async Task A_key_that_fails_part_way_through_a_meal_is_taken_back_from_the_half_that_was_keyed()
    {
        var correlationId = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), CorrelationId = correlationId, Insulin = 2 };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), CorrelationId = correlationId, Carbs = 30 };
        var failure = new TimeoutException("the carbs' key write failed");

        _tempBasalRepo.As<ILegacyKeyedRepository<TempBasal>>()
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TempBasal?)null);
        var boluses = _bolusRepo.As<ILegacyKeyedRepository<Bolus>>();
        boluses
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => bolus);
        boluses.Setup(r => r.GetByIdAsync(bolus.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => bolus);
        boluses
            .Setup(r => r.UpdateAsync(bolus.Id, It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Bolus model, WriteOrigin _, CancellationToken _) => bolus = model);
        _carbRepo.As<ILegacyKeyedRepository<CarbIntake>>()
            .Setup(r => r.UpdateAsync(carbs.Id, It.IsAny<CarbIntake>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _bolusRepo.Setup(r => r.GetByCorrelationIdAsync(correlationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [bolus]);
        _carbRepo.Setup(r => r.GetByCorrelationIdAsync(correlationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [carbs]);
        LegacyTreatmentRepositoryMockExtensions.AnswersCorrelationIdsPerId(_bolusRepo, _carbRepo);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = bolus.Id.ToString() }]);

        var act = () => _service.EditAsync(
            MongoObjectId.FromGuid(bolus.Id), (stored, _) => Task.FromResult(new TreatmentEdit(stored)));

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);
        bolus.LegacyId.Should().BeNull();
    }
}
