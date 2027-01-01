using FluentAssertions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>What a temp basal sent with a dose is identified by, which was hashed with the dose as its rate or length.</summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerTempBasalDoseTests
{
    private static Treatment Sent(double? rate, double? duration, double? percent = null, double? carbs = 24) => new()
    {
        EventType = "Temp Basal",
        Mills = 1700000000000,
        Percent = percent,
        Insulin = 2,
        Carbs = carbs,
        Rate = rate,
        Duration = duration,
    };

    /// <summary>An upload with no id sent again must find its rows, or its insulin is stored twice.</summary>
    [Theory]
    [InlineData(-50.0)]
    [InlineData(null)]
    public void TheContentIdStays(double? percent)
    {
        TreatmentDecomposer.ContentId(Sent(null, 30, percent)).Should().Be(TreatmentDecomposer.ContentId(Sent(4, 30, percent)));
        TreatmentDecomposer.ContentId(Sent(1, null, percent)).Should().Be(TreatmentDecomposer.ContentId(Sent(1, 120, percent)));
    }

    /// <summary>
    /// A row stored with its rate or length worked out from the dose is written again when Nightscout sends it again.
    /// Every other row keeps its fingerprint, and whether a dose is stored beside it changes none.
    /// </summary>
    [Fact]
    public void TheUpstreamFingerprintChangesForAWronglyStoredRowAlone()
    {
        string Of(Treatment t) => TreatmentDecomposer.UpstreamFingerprint(t);

        Of(Sent(null, 30, -50)).Should().NotBe(Of(Sent(4, 30, -50)));
        Of(Sent(1, null)).Should().NotBe(Of(Sent(1, 120)));

        Treatment WithNoInsulin(double? rate)
        {
            var treatment = Sent(rate, 30, -50, carbs: null);
            treatment.Insulin = 0;
            return treatment;
        }
        Of(WithNoInsulin(null)).Should().NotBe(Of(WithNoInsulin(0)));
        TreatmentDecomposer.ContentId(WithNoInsulin(null)).Should().Be(TreatmentDecomposer.ContentId(WithNoInsulin(0)));

        Of(Sent(null, 30, -50, carbs: null)).Should().Be(Of(Sent(4, 30, -50, carbs: null)));
        var marked = Sent(null, 30, -50, carbs: null);
        marked.HasDoseBeside = true;
        Of(marked).Should().Be(Of(Sent(null, 30, -50, carbs: null)));
    }
}
