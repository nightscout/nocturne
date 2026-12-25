using System.Reflection;
using System.Text.Json;
using Nocturne.Core.Oref;
using Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Devices;

/// <summary>
/// What oref is sent: the profile, the glucose, the insulin and carbs on board, and the doses, serialized with the
/// options <see cref="OrefService"/> uses. They are private and every call that uses them goes to the native library,
/// so the test reads them by reflection.
/// </summary>
public class OrefProfileSerializationTests
{
    private static readonly JsonSerializerOptions ServiceOptions =
        (JsonSerializerOptions)typeof(OrefService)
            .GetField("JsonOptions", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    [Fact]
    public void AProfileWithNoCarbRatio_IsSentWithNoCarbRatioKey()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 4.0, CarbRatio = null }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("carbRatio", out _).Should().BeFalse();
    }

    [Fact]
    public void AProfileWithACarbRatio_IsSentWithIt()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 4.0, CarbRatio = 12.5 }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("carbRatio").GetDouble().Should().Be(12.5);
    }

    [Fact]
    public void AnInsulinsPeak_IsSentUnderEachKeyOrefReadsItFrom()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 5, Peak = 55 }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("peak").GetInt32().Should().Be(55);
        document.RootElement.GetProperty("insulinPeakTime").GetInt32().Should().Be(55);
        document.RootElement.GetProperty("useCustomPeakTime").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void WithNoPeak_OrefIsLeftOnThePeakOfItsCurve()
    {
        var json = JsonSerializer.Serialize(new OrefProfile { Dia = 5, Curve = "ultra-rapid" }, ServiceOptions);

        using var document = JsonDocument.Parse(json);
        document.RootElement.TryGetProperty("peak", out _).Should().BeFalse();
        document.RootElement.TryGetProperty("insulinPeakTime", out _).Should().BeFalse();
        document.RootElement.GetProperty("useCustomPeakTime").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void OrefsCob_IsReadFromTheKeyItAnswersIn()
    {
        JsonSerializer.Deserialize<Nocturne.Core.Oref.Models.CobResult>("""{"mealCob":23.2,"carbsAbsorbed":36.8}""", ServiceOptions)!.Cob.Should().Be(23.2);
        JsonSerializer.Deserialize<Nocturne.Core.Oref.Models.CobResult>("""{"carbsAbsorbed":36.8}""", ServiceOptions)!.Cob.Should().BeNull();
    }

    /// <summary>
    /// oref reads a key it does not know as absent and works with 0 or a default, so a renamed key changes the
    /// forecast with no error.
    /// </summary>
    [Fact]
    public void WhatTheForecastIsWorkedOutFrom_IsSentUnderTheKeysOrefReads()
    {
        var inputs = new DetermineBasalInputs
        {
            Profile = new OrefProfile
            {
                Dia = 6, CurrentBasal = 0.8, Sens = 45, CarbRatio = 9, MinBg = 95, MaxBg = 115, MaxIob = 7, MaxBasal = 3, MaxDailyBasal = 1.5,
                Curve = "ultra-rapid",
            },
            GlucoseStatus = new GlucoseStatus { Glucose = 140, Delta = -3, ShortAvgDelta = -2, LongAvgDelta = -1, Date = 1000 },
            IobData = new IobData { Iob = 1.5, Activity = 0.02, BasalIob = 0.5, BolusIob = 1, Time = 2000 },
            CurrentTemp = new CurrentTemp { Rate = 0.8, Duration = 30 },
            AutosensData = new AutosensData { Ratio = 1.1 },
            MealData = new MealData { Cob = 25 },
            CurrentTimeMillis = 3000,
        };

        using var sent = JsonDocument.Parse(JsonSerializer.Serialize(inputs, ServiceOptions));

        double Sent(string part, string key) => sent.RootElement.GetProperty(part).GetProperty(key).GetDouble();
        new[] { "dia", "currentBasal", "sens", "carbRatio", "minBg", "maxBg", "maxIob", "maxBasal", "maxDailyBasal" }
            .Select(key => Sent("profile", key)).Should().Equal(6, 0.8, 45, 9, 95, 115, 7, 3, 1.5);
        sent.RootElement.GetProperty("profile").GetProperty("curve").GetString().Should().Be("ultra-rapid");
        new[] { "glucose", "delta", "shortAvgdelta", "longAvgdelta", "date" }
            .Select(key => Sent("glucoseStatus", key)).Should().Equal(140, -3, -2, -1, 1000);
        new[] { "iob", "activity", "basalIob", "bolusIob", "time" }
            .Select(key => Sent("iobData", key)).Should().Equal(1.5, 0.02, 0.5, 1, 2000);
        (Sent("currentTemp", "rate"), Sent("currentTemp", "duration")).Should().Be((0.8, 30));
        Sent("autosensData", "ratio").Should().Be(1.1);
        Sent("mealData", "mealCob").Should().Be(25);
        sent.RootElement.GetProperty("currentTimeMillis").GetInt64().Should().Be(3000);
    }

    [Fact]
    public void ADose_IsSentWithItsTimeInMilliseconds_AndNothingThatIsNotKnown()
    {
        using var sent = JsonDocument.Parse(JsonSerializer.Serialize(
            new[]
            {
                new OrefTreatment { EventType = "Temp Basal", Mills = 5000, Rate = 1.2, Duration = 7.5 },
                new OrefTreatment { EventType = "Meal Bolus", Mills = 6000, Insulin = 4, Carbs = 40 },
            }, ServiceOptions));

        sent.RootElement[0].EnumerateObject().Select(p => (p.Name, p.Value.ToString()))
            .Should().BeEquivalentTo([("_type", "Temp Basal"), ("date", "5000"), ("rate", "1.2"), ("duration", "7.5")]);
        sent.RootElement[1].EnumerateObject().Select(p => (p.Name, p.Value.ToString()))
            .Should().BeEquivalentTo([("_type", "Meal Bolus"), ("date", "6000"), ("insulin", "4"), ("carbs", "40")]);
    }
}
