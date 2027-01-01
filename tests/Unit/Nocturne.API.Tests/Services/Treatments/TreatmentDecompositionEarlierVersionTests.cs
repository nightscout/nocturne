using FluentAssertions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// The batch holds versions A1, B and A2 of two treatments. A2 was refused after some of its records were stored, and
/// A1 was written in its place.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecompositionEarlierVersionTests
{
    private static readonly Guid RefusedGroup = Guid.NewGuid();
    private static readonly Guid OtherGroup = Guid.NewGuid();
    private static readonly Guid EarlierGroup = Guid.NewGuid();

    private readonly TreatmentDecomposition _batch = new();
    private readonly TreatmentDecomposition _earlier = new();
    private readonly Bolus _other = new() { Id = Guid.NewGuid(), LegacyId = "b", CorrelationId = OtherGroup };

    public TreatmentDecompositionEarlierVersionTests()
    {
        _batch.Begin([RefusedGroup, OtherGroup, RefusedGroup]);
        _batch.CreatedRecords.Add(_other);
        _batch.Reject(2, new InvalidOperationException());
        _earlier.Begin([EarlierGroup]);
    }

    private void Take() => _batch.TakeEarlierVersions([0], new HashSet<string> { "a" }, _earlier);

    [Fact]
    public void TheSpanKeptForTheEarlierVersionIsKeptForItsPlaceInTheBatch()
    {
        _earlier.KeepSpan(0, StateSpanCategory.DataExclusion);

        _batch.TakeEarlierVersions([2], new HashSet<string> { "a" }, _earlier);

        _batch.SpansKept.Should().Equal(new Dictionary<int, StateSpanCategory> { [2] = StateSpanCategory.DataExclusion });
    }

    [Fact]
    public void WhatTheRefusedVersionStoredIsReplaced_AndARowItCreatedStaysNew()
    {
        var row = Guid.NewGuid();
        var span = Guid.NewGuid();
        _batch.CreatedRecords.Add(new Bolus { Id = row, LegacyId = "a", CorrelationId = RefusedGroup, Insulin = 3 });
        _batch.UpdatedRecords.Add(new Note { Id = Guid.NewGuid(), LegacyId = "a", CorrelationId = RefusedGroup });
        _batch.UpdatedRecords.Add(new StateSpan { RecordId = span, OriginalId = "a" });
        var bolus = new Bolus { Id = row, LegacyId = "a", CorrelationId = EarlierGroup, Insulin = 2 };
        var carbs = new CarbIntake { Id = Guid.NewGuid(), LegacyId = "a", CorrelationId = EarlierGroup };
        _earlier.UpdatedRecords.AddRange([bolus, carbs]);

        Take();

        _batch.CreatedRecords.Should().Equal(_other, bolus);
        _batch.UpdatedRecords.Should().Equal(carbs);
        _batch.Of(0).StoredRecords.Should().Equal(bolus, carbs);
        _batch.Of(1).StoredRecords.Should().Equal(_other);
        _batch.Of(2).StoredRecords.Should().BeEmpty();
        _batch.Stored().Should().BeEquivalentTo([0, 1]);
    }

    [Fact]
    public void WhatTheEarlierVersionReportsIsKeptUnderItsOwnIndex()
    {
        var refusal = new InvalidOperationException();
        _earlier.Reject(0, refusal);
        _earlier.Invalidate(0);
        (_earlier.SkippedDeleted, _earlier.SkippedUnsupported) = (1, 2);

        Take();

        _batch.Rejected.Should().ContainKeys(0, 2).And.HaveCount(2);
        _batch.Rejected[0].Should().BeSameAs(refusal);
        _batch.Invalidated.Should().Equal(0);
        (_batch.SkippedDeleted, _batch.SkippedUnsupported).Should().Be((1, 2));
    }

    [Fact]
    public void AnEarlierVersionThatStoppedBeforeItsGroupsWereKnown_LeavesTheBatchAsItWas()
    {
        var part = new Bolus { Id = Guid.NewGuid(), LegacyId = "a", CorrelationId = RefusedGroup };
        _batch.CreatedRecords.Add(part);

        _batch.TakeEarlierVersions([0], new HashSet<string>(), new TreatmentDecomposition());

        _batch.Groups.Should().Equal(RefusedGroup, OtherGroup, RefusedGroup);
        _batch.CreatedRecords.Should().Equal(_other, part);
    }
}
