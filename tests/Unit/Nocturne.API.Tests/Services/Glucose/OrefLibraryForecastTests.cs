using Nocturne.API.Services.Glucose;
using Nocturne.Core.Oref;
using Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>
/// What the native library answers to what the forecast hands it. The library is not in this repository, so
/// where it is not loaded, as in CI, these are skipped; the tests beside them pin what is handed over.
/// </summary>
public class OrefLibraryForecastTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-03-22T12:00:00Z");

    private static OrefProfile Profile(string? curve = "rapid-acting", int? peak = null) =>
        new() { Dia = 5, CurrentBasal = 1, Sens = 50, CarbRatio = 10, Curve = curve, Peak = peak };

    private static long Ago(int minutes) => Now.AddMinutes(-minutes).ToUnixTimeMilliseconds();

    [OrefLibraryTheory]
    [InlineData(1, 1, 42.4)]
    [InlineData(1, 5, 42.4)]
    [InlineData(2, 1, 23.2)]
    [InlineData(2, 5, 23.2)]
    [InlineData(3, 1, 4)]
    [InlineData(3, 5, 4)]
    [InlineData(5, 1, 0)]
    [InlineData(5, 5, 0)]
    public void SixtyGrams_AreAbsorbedAsTheHoursPass(int hours, int sensorMinutes, double cob)
    {
        var readings = Enumerable.Range(0, (hours * 60 + 15) / sensorMinutes + 1)
            .Select(i => new GlucoseReading { Sgv = 150, Date = Ago(i * sensorMinutes) });

        var result = OrefService.CalculateCob(
            Profile(), OrefGlucose.EveryFiveMinutes(readings),
            [new OrefTreatment { EventType = "Meal Bolus", Mills = Ago(hours * 60), Carbs = 60 }], Now);

        result!.Cob.Should().BeApproximately(cob, 0.01);
    }

    [OrefLibraryTheory]
    [InlineData("rapid-acting", null, 2.551, 0.0164)]
    [InlineData("rapid-acting", 75, 2.551, 0.0164)]
    [InlineData("rapid-acting", 55, 2.34, 0.022)]
    [InlineData("ultra-rapid", null, 2.34, 0.022)]
    [InlineData(null, null, 2.551, 0.0164)]
    public void ThreeUnitsAfter45Minutes_ActByTheInsulinsPeak(string? curve, int? peak, double iob, double activity)
    {
        var result = OrefService.CalculateIob(
            Profile(curve, peak), [new OrefTreatment { EventType = "Correction Bolus", Mills = Ago(45), Insulin = 3 }], Now);

        result!.Iob.Should().BeApproximately(iob, 0.0005);
        result.Activity.Should().BeApproximately(activity, 0.00005);
    }

    [OrefLibraryTheory]
    [InlineData(1)]
    [InlineData(5)]
    public void AFallOfTwoEachMinute_ForecastsTheSameWhateverTheSensor(int sensorMinutes)
    {
        var readings = Enumerable.Range(0, 45 / sensorMinutes + 1)
            .Select(i => new GlucoseReading { Sgv = 100 + 2 * i * sensorMinutes, Date = Ago(i * sensorMinutes) });
        var status = OrefGlucose.StatusOf(OrefGlucose.EveryFiveMinutes(readings))!;

        var forecast = OrefService.GetPredictions(Profile(), status, new IobData(), new CurrentTemp { Rate = 1 }, Now);

        // 30 minutes ahead; read as 2 mg/dL in five minutes, the fall gave 95.6.
        forecast!.PredictedBg![6].Should().BeApproximately(77.9, 0.05);
    }
}

/// <summary>A theory over the native oref library, skipped where that is not loaded.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OrefLibraryTheoryAttribute : TheoryAttribute
{
    public OrefLibraryTheoryAttribute()
    {
        if (!OrefService.IsAvailable())
            Skip = "The native oref library is not loaded.";
    }
}
