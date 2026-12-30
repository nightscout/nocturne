using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>Which of a set of activations <see cref="ProfileActivationSelection"/> picks at a moment.</summary>
[Trait("Category", "Unit")]
public sealed class ProfileActivationSelectionTests
{
    private const long Hour = 3_600_000;

    private static ProfileActivation Uploaded(long mills, ProfileActivationPhase phase, long? durationMs = null) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
        Phase = phase,
        Origin = ProfileActivationOrigin.Uploader,
        App = "AAPS",
        RequestedDurationMs = durationMs,
    };

    [Fact]
    public void ARequestFromTheMomentItsSourceFirstReports_NeverAppliesOnItsOwn()
    {
        var earlier = Uploaded(9 * Hour, ProfileActivationPhase.Requested);
        var atFirstReport = Uploaded(10 * Hour, ProfileActivationPhase.Requested);
        var report = Uploaded(10 * Hour, ProfileActivationPhase.Effective);

        ProfileActivationSelection.Eligible([earlier, atFirstReport, report], new Dictionary<string, long> { ["AAPS"] = 10 * Hour })
            .Should().Equal(earlier, report);
    }

    [Fact]
    public void WhatAPumpReports_IsNotASwitchRecordedHere()
    {
        var report = Uploaded(Hour, ProfileActivationPhase.Effective);
        var recorded = new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(2 * Hour).UtcDateTime,
            Phase = ProfileActivationPhase.Requested,
            Origin = ProfileActivationOrigin.User,
            DataSource = DataSources.ManualEntry,
        };

        ProfileActivationSelection.NativeAt([report], 3 * Hour).Should().BeNull();
        ProfileActivationSelection.NativeAt([report, recorded], Hour).Should().BeNull("it starts an hour later");
        ProfileActivationSelection.NativeAt([report, recorded], 3 * Hour).Should().BeSameAs(recorded);
        ProfileActivationSelection.ReportedAt([report, recorded], 3 * Hour).Should().BeSameAs(report);
        ProfileActivationSelection.At([report, recorded], 3 * Hour).Should().BeSameAs(report, "the pump runs what it reports");
    }

    [Fact]
    public void ASwitchWithALengthBelowZeroStoredWithNoEnd_NeverApplies()
    {
        var never = Uploaded(0, ProfileActivationPhase.Requested, durationMs: -1);

        ProfileActivationSelection.At([never], 0).Should().BeNull();
        ProfileActivationSelection.At([never], 60_000).Should().BeNull();
        ProfileActivationSelection.Segments([never], 0, 60_000).Should().BeEmpty();
    }

    [Fact]
    public void ATemporarySwitchStoredWithNoEnd_StopsAfterTheLengthItAskedFor()
    {
        var permanent = Uploaded(Hour, ProfileActivationPhase.Effective);
        var temporary = Uploaded(2 * Hour, ProfileActivationPhase.Effective, durationMs: Hour);

        ProfileActivationSelection.At([permanent, temporary], 3 * Hour - 1).Should().BeSameAs(temporary);
        ProfileActivationSelection.At([permanent, temporary], 3 * Hour).Should().BeSameAs(permanent);
        ProfileActivationSelection.Segments([permanent, temporary], 0, 4 * Hour).Should().Equal(
            (Hour, 2 * Hour, permanent), (2 * Hour, 3 * Hour, temporary), (3 * Hour, 4 * Hour, permanent));
        ProfileActivationSelection.Segments([permanent, temporary], 0, 2 * Hour - 1).Should().Equal((Hour, 2 * Hour - 1, permanent));
    }

    /// <summary>The segments say of every moment what a look at that moment says.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SegmentsAgreeWithEachMoment(int seed)
    {
        var random = new Random(seed);
        var activations = Enumerable.Range(0, 60).Select(_ =>
        {
            var activation = Uploaded(
                random.Next(0, 100), random.Next(3) == 0 ? ProfileActivationPhase.Effective : ProfileActivationPhase.Requested,
                random.Next(4) switch { 0 => null, 1 => -1, _ => random.Next(1, 20) });
            if (random.Next(3) == 0)
                (activation.Origin, activation.App, activation.DataSource) = (ProfileActivationOrigin.User, null, DataSources.ManualEntry);
            if (random.Next(3) == 0)
                activation.EndTimestamp = activation.StartTimestamp.AddMilliseconds(random.Next(0, 30));
            return activation;
        }).ToList();

        var segments = ProfileActivationSelection.Segments(activations, 10, 90);

        for (var at = 10; at < 90; at++)
            segments.Where(s => s.Start <= at && at < s.End).Select(s => s.Active).SingleOrDefault()
                .Should().BeSameAs(ProfileActivationSelection.At(activations, at));
    }
}
