using FluentAssertions;
using Nocturne.API.Services.ConnectorPublishing;
using Xunit;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

public class RepublishByFingerprintTests
{
    [Theory]
    [InlineData(new string?[] { null }, nameof(FingerprintVerdict.Stamp))]
    [InlineData(new string?[] { null, null }, nameof(FingerprintVerdict.Stamp))]
    [InlineData(new string?[] { "now" }, nameof(FingerprintVerdict.Keep))]
    [InlineData(new string?[] { "now", "now" }, nameof(FingerprintVerdict.Keep))]
    [InlineData(new string?[] { "old" }, nameof(FingerprintVerdict.Write))]
    [InlineData(new string?[] { "now", "old" }, nameof(FingerprintVerdict.Write))]
    [InlineData(new string?[] { null, "now" }, nameof(FingerprintVerdict.Write))]
    [InlineData(new string?[] { null, "old" }, nameof(FingerprintVerdict.Write))]
    public void TheVerdictFollowsWhatTheRowsCarry(string?[] prior, string expected)
    {
        RepublishByFingerprint.Verdict(prior, "now").ToString().Should().Be(expected);
    }

    [Fact]
    public async Task OnlyTheRecordsToStampAreCollectedAndOnlyOnceTheyExist()
    {
        var byFingerprint = new RepublishByFingerprint();

        byFingerprint.ShouldWrite("a", [null], "fa").Should().BeFalse();
        byFingerprint.ShouldWrite("b", ["fb"], "fb").Should().BeFalse();
        byFingerprint.ShouldWrite("c", ["old"], "fc").Should().BeTrue();

        IReadOnlyDictionary<string, string>? stamped = null;
        await byFingerprint.StampAsync(baselines => { stamped = baselines; return Task.CompletedTask; });

        stamped.Should().BeEquivalentTo(new Dictionary<string, string> { ["a"] = "fa" });
    }

    [Fact]
    public async Task NothingIsStampedWhenNoRecordNeedsABaseline()
    {
        var byFingerprint = new RepublishByFingerprint();
        byFingerprint.ShouldWrite("a", ["fa"], "fa");

        var called = false;
        await byFingerprint.StampAsync(_ => { called = true; return Task.CompletedTask; });

        called.Should().BeFalse();
    }
}
