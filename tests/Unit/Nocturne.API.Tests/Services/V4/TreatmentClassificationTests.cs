using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The records a treatment of each known event type decomposes into, with and without insulin, carbs and
/// notes. A cell names the tables written, then <c>|span</c> when the treatment is stored as a state span and
/// <c>|nothing</c> when it is stored as nothing.
/// </summary>
public class TreatmentClassificationTests : IDisposable
{
    private readonly NocturneDbContext _context = TestDbContextFactory.CreateInMemoryContext();

    private readonly Func<Treatment, string> _describe;
    private readonly Func<Treatment, string[]> _logged;
    private readonly Func<Treatment, bool> _doseKeepsEventType;

    public TreatmentClassificationTests()
    {
        var logs = TreatmentDecomposerDoubles.Logger();
        var decomposer = TreatmentDecomposerDoubles.Build(_context.AsFactory(), logger: logs);
        _logged = treatment =>
        {
            logs.Entries.Clear();
            decomposer.ClassifyTreatment(treatment);
            return [.. logs.Messages];
        };
        _doseKeepsEventType = treatment => decomposer.ClassifyTreatment(treatment).KeepsUploadedEventType;
        _describe = treatment =>
        {
            var c = decomposer.ClassifyTreatment(treatment);
            return string.Join("+", c.Tables.Select(t => t.Name).Order())
                + (c.WritesSpan ? "|span" : "")
                + (c.ProducesNothing ? "|nothing" : "");
        };
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private static readonly Dictionary<string, string[]> Expected = new()
    {
        ["Meal Bolus"] = ["Bolus+CarbIntake", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+CarbIntake+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Correction Bolus"] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Carb Correction"] = ["CarbIntake", "Bolus", "CarbIntake", "Bolus+CarbIntake", "CarbIntake+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Temp Basal"] = ["TempBasal", "TempBasal", "TempBasal", "Bolus+CarbIntake+TempBasal", "Note+TempBasal", "Note+TempBasal", "Note+TempBasal", "Bolus+CarbIntake+Note+TempBasal"],
        ["Basal"] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["BG Check"] = ["BGCheck", "BGCheck", "BGCheck", "BGCheck+Bolus+CarbIntake", "BGCheck+Note", "BGCheck+Note", "BGCheck+Note", "BGCheck+Bolus+CarbIntake+Note"],
        ["Automatic Bolus"] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Pump Alarm"] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Pump Suspend"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Pump Resume"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Reservoir Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Site Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Profile Switch"] = ["ProfileActivation", "ProfileActivation", "ProfileActivation", "Bolus+CarbIntake+ProfileActivation", "ProfileActivation", "ProfileActivation", "ProfileActivation", "Bolus+CarbIntake+ProfileActivation"],
        ["SMB"] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Snack Bolus"] = ["Bolus+CarbIntake", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+CarbIntake+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Bolus Wizard"] = ["BolusCalculation", "Bolus+BolusCalculation", "BolusCalculation", "Bolus+BolusCalculation+CarbIntake", "BolusCalculation+Note", "Bolus+BolusCalculation+Note", "BolusCalculation+Note", "Bolus+BolusCalculation+CarbIntake+Note"],
        ["Combo Bolus"] = ["Bolus+CarbIntake", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+CarbIntake+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Bolus"] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Sensor Start"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Sensor Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Sensor Stop"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Insulin Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Pump Battery Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Pod Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Pod Activated"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Pod Deactivated"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Cannula Change"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Transmitter Sensor Insert"] = ["DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent", "DeviceEvent", "DeviceEvent", "DeviceEvent", "Bolus+CarbIntake+DeviceEvent"],
        ["Temporary Override"] = ["|span", "|span", "|span", "Bolus+CarbIntake|span", "|span", "|span", "|span", "Bolus+CarbIntake|span"],
        ["Temporary Override Cancel"] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Temporary Target"] = ["|span", "|span", "|span", "Bolus+CarbIntake|span", "|span", "|span", "|span", "Bolus+CarbIntake|span"],
        ["Temporary Target Cancel"] = ["|span", "|span", "|span", "Bolus+CarbIntake|span", "|span", "|span", "|span", "Bolus+CarbIntake|span"],
        ["Note"] = ["Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Announcement"] = ["Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Exercise"] = ["|span", "|span", "|span", "Bolus+CarbIntake|span", "|span", "|span", "|span", "Bolus+CarbIntake|span"],
        ["External Insulin"] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Carbs"] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["OpenAPS Offline"] = ["|span", "Bolus", "CarbIntake", "Bolus+CarbIntake", "|span", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Temp Basal Start"] = ["TempBasal", "TempBasal", "TempBasal", "Bolus+CarbIntake+TempBasal", "Note+TempBasal", "Note+TempBasal", "Note+TempBasal", "Bolus+CarbIntake+Note+TempBasal"],
        ["TempBasal"] = ["TempBasal", "TempBasal", "TempBasal", "Bolus+CarbIntake+TempBasal", "Note+TempBasal", "Note+TempBasal", "Note+TempBasal", "Bolus+CarbIntake+Note+TempBasal"],
        [""] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["Unknown Event"] = ["|nothing", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        [" bolus "] = ["Bolus", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
        ["snack bolus"] = ["Bolus+CarbIntake", "Bolus", "CarbIntake", "Bolus+CarbIntake", "Bolus+CarbIntake+Note", "Bolus+Note", "CarbIntake+Note", "Bolus+CarbIntake+Note"],
    };

    private static readonly string[] Flags = ["none", "insulin", "carbs", "insulin and carbs", "notes", "insulin and notes", "carbs and notes", "all"];

    public static TheoryData<string> EventTypes()
    {
        var data = new TheoryData<string>();
        foreach (var eventType in Expected.Keys)
            data.Add(eventType);
        return data;
    }

    [Fact]
    public void EveryKnownEventTypeIsListed()
    {
        var known = typeof(TreatmentTypes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!)
            .Concat(TreatmentTypeMaps.DeviceEventTypeMap.Keys);

        Expected.Keys.Should().Contain(known);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void AnEventTypeWritesTheTablesListedForIt(string eventType)
    {
        for (var flags = 0; flags < 8; flags++)
        {
            var treatment = new Treatment
            {
                EventType = eventType,
                Insulin = (flags & 1) != 0 ? 2 : null,
                Carbs = (flags & 2) != 0 ? 20 : null,
                Notes = (flags & 4) != 0 ? "n" : null,
            };

            _describe(treatment).Should().Be(Expected[eventType][flags], $"{eventType} with {Flags[flags]}");
        }
    }

    [Fact]
    public void AnUnreadExtendedPartLeavesTheInsulinGivenAtOnce() =>
        _describe(new Treatment { EventType = "Combo Bolus", Insulin = 3, Carbs = 20, Relative = 1, UnreadDoses = UnreadDoses.Rate })
            .Should().Be("Bolus+CarbIntake");

    /// <summary>The document may have been the bolus that is stored, and what it says now cannot be read.</summary>
    [Fact]
    public void AnUnreadExtendedPartAloneDropsNoStoredBolus()
    {
        using var context = TestDbContextFactory.CreateInMemoryContext();
        TreatmentDecomposerDoubles.Build(context.AsFactory())
            .ClassifyTreatment(new Treatment { EventType = "Combo Bolus", EnteredInsulin = 3, Duration = 60, UnreadDoses = UnreadDoses.Rate })
            .Keeps.Should().BeEquivalentTo([typeof(Nocturne.Core.Models.V4.Bolus), typeof(Nocturne.Core.Models.V4.TempBasal)]);
    }

    [Theory]
    [InlineData(null, null, "TempBasal")]
    [InlineData(0.0, 0.0, "TempBasal")]
    [InlineData(2.0, null, "Bolus+TempBasal")]
    [InlineData(null, 20.0, "CarbIntake+TempBasal")]
    [InlineData(2.0, 20.0, "Bolus+CarbIntake+TempBasal")]
    public void AComboBolusWritesItsExtendedPartAndNoEmptyDoseBesideIt(double? insulin, double? carbs, string tables) =>
        _describe(new Treatment { EventType = "Combo Bolus", Relative = 1, Duration = 60, Insulin = insulin, Carbs = carbs })
            .Should().Be(tables);

    /// <summary>Two records under the event type would be served as two events, such as two site changes.</summary>
    [Theory]
    [InlineData("Snack Bolus", true)]
    [InlineData("Note", true)]
    [InlineData("Site Change", false)]
    [InlineData("Pump Suspend", false)]
    [InlineData("BG Check", false)]
    [InlineData("Bolus Wizard", false)]
    [InlineData("Temporary Override", false)]
    public void ADoseTakesTheEventTypeOnlyWhenNoOtherRecordIsServedUnderIt(string eventType, bool takes)
    {
        _doseKeepsEventType(new Treatment { EventType = eventType, Insulin = 2, Carbs = 20 }).Should().Be(takes);
    }

    [Theory]
    [InlineData(2.0, null, true)]
    [InlineData(null, 20.0, true)]
    [InlineData(null, null, false)]
    public void AnUnrecognizedEventTypeIsLoggedOnlyWhenItsDataIsStored(double? insulin, double? carbs, bool logged)
    {
        var messages = _logged(new Treatment { EventType = "Unknown Event", Insulin = insulin, Carbs = carbs });

        messages.Should().HaveCount(logged ? 1 : 0);
    }

    [Theory]
    [InlineData("Correction Bolus", null, 20.0)]
    [InlineData("Carb Correction", 2.0, null)]
    public void AKnownEventTypeCarryingOnlyTheOtherHalfIsNotLoggedAsUnrecognized(string eventType, double? insulin, double? carbs)
    {
        _logged(new Treatment { EventType = eventType, Insulin = insulin, Carbs = carbs }).Should().BeEmpty();
    }

    [Fact]
    public void AnEffectiveProfileSwitchWritesAnActivation()
    {
        var treatment = new Treatment { EventType = "Note", OriginalProfileName = "Day", Notes = "n" };

        _describe(treatment).Should().Be("ProfileActivation");
        treatment.Insulin = 2;
        treatment.Carbs = 20;
        _describe(treatment).Should().Be("Bolus+CarbIntake+ProfileActivation");
    }

    [Fact]
    public void AnExerciseFromTrioIsStoredAsASpan()
    {
        var treatment = new Treatment { EventType = "Exercise", EnteredBy = "Trio", Notes = "n" };

        _describe(treatment).Should().Be("|span");
    }
}
