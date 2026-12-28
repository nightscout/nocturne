using FluentAssertions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A source that starts to serve the xDrip fields beside <c>metric</c> has edited nothing, so its step records
/// keep the fingerprints they were stored with. A Nightscout source has only the xDrip fields.
/// </summary>
[Trait("Category", "Unit")]
public class StepFingerprintTests
{
    [Fact]
    public void AStepRecordANocturneServes_KeepsItsFingerprintsWithTheXDripFields()
    {
        var before = Steps(("metric", 10), ("source", 2));
        var after = Steps(("metric", 10), ("source", 2), ("steps", 10), ("timeStamp", 5L));

        ActivityDecomposer.UpstreamFingerprint(after).Should().Be(ActivityDecomposer.UpstreamFingerprint(before));
        WriteBackFingerprint.Of(after).Should().Be(WriteBackFingerprint.Of(before));
    }

    [Fact]
    public void AStepRecordNightscoutServes_IsReadByItsXDripFields()
    {
        var before = Steps(("steps", 10), ("timeStamp", 5L));
        var after = Steps(("steps", 11), ("timeStamp", 5L));

        ActivityDecomposer.UpstreamFingerprint(after).Should().NotBe(ActivityDecomposer.UpstreamFingerprint(before));
        WriteBackFingerprint.Of(after).Should().NotBe(WriteBackFingerprint.Of(before));
    }

    private static Activity Steps(params (string Key, object Value)[] fields) => new()
    {
        Type = StepCount.XDripStepsTotalType,
        Mills = 5,
        AdditionalProperties = fields.ToDictionary(f => f.Key, f => f.Value),
    };
}
