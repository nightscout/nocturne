using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The insulin of a temp basal is what it delivered, unless it is a dose sent with it, which is stored as a bolus. A
/// rate or a length worked out from that dose would count its insulin twice.
/// </summary>
[Trait("Category", "Unit")]
public class TempBasalDoseTests
{
    public static TheoryData<string, Action<Treatment>> Doses => new()
    {
        { "carbs", t => t.Carbs = 24 },
        { "fat", t => t.Fat = 10 },
        { "protein", t => t.Protein = 10 },
        { "carbs that cannot be read", t => t.UnreadDoses = UnreadDoses.Carbs },
        { "a stored dose", t => t.HasDoseBeside = true },
    };

    [Theory]
    [MemberData(nameof(Doses))]
    public void ADoseGivesATempBasalNoRate(string beside, Action<Treatment> with)
    {
        var treatment = new Treatment { EventType = "Temp Basal", Duration = 30, Insulin = 2 };
        treatment.Rate.Should().Be(4, "the insulin alone is what it delivered");

        with(treatment);

        (treatment.Rate, treatment.Absolute, treatment.Relative).Should().Be((null, null, null), beside);
        var served = JsonSerializer.SerializeToElement(treatment);
        foreach (var field in new[] { "rate", "absolute", "relative" })
            (served.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null).Should().BeFalse(field);
    }

    [Theory]
    [MemberData(nameof(Doses))]
    public void ADoseGivesATempBasalNoLength(string beside, Action<Treatment> with)
    {
        var treatment = new Treatment { EventType = "Temp Basal", Absolute = 1, Insulin = 2 };
        treatment.Duration.Should().Be(120, "the insulin alone is what it delivered");

        with(treatment);

        treatment.Duration.Should().Be(0, beside);
        treatment.LengthInMilliseconds.Should().Be(0);
        treatment.Rate.Should().Be(1);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void InsulinThatIsNoDeliveryGivesNoRateAndNoLength(double insulin)
    {
        new Treatment { EventType = "Temp Basal", Duration = 30, Insulin = insulin }.Rate.Should().BeNull();
        new Treatment { EventType = "Temp Basal", Rate = 1, Insulin = insulin }.Duration.Should().Be(0);
    }

    [Fact]
    public void ARateAndALengthThatWereSentStayBesideADose()
    {
        var treatment = new Treatment { EventType = "Temp Basal", Duration = 30, Rate = 0.7, Percent = -30, Insulin = 2, Carbs = 24 };

        (treatment.Rate, treatment.Duration).Should().Be((0.7, 30));
    }

    /// <summary>Rows keep fingerprints made when any insulin stood for what a temp basal delivered.</summary>
    [Theory]
    [InlineData(-50.0)]
    [InlineData(null)]
    public void TheFingerprintOfASentDocumentStays(double? percent)
    {
        Treatment Sent(double? rate, double? duration) => new()
        {
            EventType = "Temp Basal",
            Mills = 1700000000000,
            Percent = percent,
            Insulin = 2,
            Carbs = 24,
            Rate = rate,
            Duration = duration,
        };

        WriteBackFingerprint.Of(Sent(null, 30)).Should().Be(WriteBackFingerprint.Of(Sent(4, 30)));
        WriteBackFingerprint.Of(Sent(1, null)).Should().Be(WriteBackFingerprint.Of(Sent(1, 120)));
    }

    /// <summary>
    /// A document pulled from Nightscout says itself that its rate cannot be read. Marked again during its write, it would
    /// be stored under another fingerprint than the next pull reads, and each pull would write it again.
    /// </summary>
    [Fact]
    public void OnlyAnUploadIsMarkedForARateThatCannotBeRead()
    {
        using var document = JsonDocument.Parse("""{"eventType":"Temp Basal","mills":1700000000000,"absolute":"abc","duration":30,"insulin":2}""");
        Treatment Read(UnreadDoses unread)
        {
            var treatment = new Treatment { EventType = "Temp Basal", Mills = 1700000000000, Duration = 30, Insulin = 2, UnreadDoses = unread };
            UnreadDoseFields.KeepSent(treatment, document.RootElement);
            treatment.HasDoseBeside = true;
            return treatment;
        }

        var pulled = Read(UnreadDoses.Rate);
        var fingerprint = WriteBackFingerprint.Of(pulled);
        UnreadDoseFields.MarkRateBesideDose(pulled);
        WriteBackFingerprint.Of(pulled).Should().Be(fingerprint);

        var uploaded = Read(UnreadDoses.None);
        UnreadDoseFields.MarkRateBesideDose(uploaded);
        uploaded.RateIsUnread.Should().BeTrue();
    }
}
