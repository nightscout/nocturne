using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class DuplicateMatchingTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("unknown", false)]
    [InlineData("Unknown", false)]
    [InlineData(DataSources.MongoDbImport, false)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    [InlineData(DataSources.NightscoutConnector, true)]
    [InlineData("xdrip", true)]
    public void OnlyASourceThatNamesOneUploaderEstablishesCrossSourceProvenance(string? source, bool expected) =>
        DuplicateMatching.CanEstablishCrossSource(source).Should().Be(expected);

    [Theory]
    [InlineData("loop", "LOOP", true)]
    [InlineData("loop", "nightscout-connector", false)]
    [InlineData("loop", null, false)]
    public void OnlyARecordOfTheSameSourceRepeatsADose(string source, string? other, bool expected)
    {
        MatchCriteria Dose(string? dataSource) => MatchCriteriaMapper.From(new BolusEntity
        {
            Timestamp = DateTime.UnixEpoch,
            Insulin = 5,
            DataSource = dataSource,
            Device = "loop://iPhone",
        });

        DuplicateMatching.IsRepeat(RecordType.Bolus, Dose(source), Dose(other)).Should().Be(expected);
    }

    /// <summary>Every amount from 0.05 to 15 in steps of 0.05, each as the nearest double to its decimal text.</summary>
    private static double Amount(int steps) => (double)(steps * 0.05m);

    private static bool SameDose(double a, double b, bool exact = false) =>
        DuplicateMatching.CriteriaMatch(
            RecordType.Bolus,
            MatchCriteriaMapper.From(new BolusEntity { Insulin = a }),
            MatchCriteriaMapper.From(new BolusEntity { Insulin = b }),
            exact);

    private static bool SameRate(double a, double b, bool exact = false) =>
        DuplicateMatching.CriteriaMatch(
            RecordType.TempBasal,
            MatchCriteriaMapper.From(new TempBasalEntity { Timestamp = DateTime.UnixEpoch, EndTimestamp = DateTime.UnixEpoch.AddMinutes(30), Rate = a }),
            MatchCriteriaMapper.From(new TempBasalEntity { Timestamp = DateTime.UnixEpoch, EndTimestamp = DateTime.UnixEpoch.AddMinutes(30), Rate = b }),
            exact);

    [Fact]
    public void DosesAndRatesOnePumpStepApartAreOneAtEverySize()
    {
        for (var steps = 1; steps <= 300; steps++)
        {
            var (size, next) = (Amount(steps), Amount(steps + 1));
            SameDose(size, next).Should().BeTrue("{0} and {1} U are one step apart", size, next);
            SameDose(next, size).Should().BeTrue("{0} and {1} U are one step apart", next, size);
            SameRate(size, next).Should().BeTrue("{0} and {1} U/h are one step apart", size, next);
            SameRate(next, size).Should().BeTrue("{0} and {1} U/h are one step apart", next, size);
        }
    }

    [Fact]
    public void DosesAndRatesMoreThanOnePumpStepApartAreTwoAtEverySize()
    {
        for (var steps = 1; steps <= 300; steps++)
        {
            var (size, further) = (Amount(steps), (double)(steps * 0.05m + 0.051m));
            SameDose(size, further).Should().BeFalse("{0} and {1} U are more than a step apart", size, further);
            SameRate(size, further).Should().BeFalse("{0} and {1} U/h are more than a step apart", size, further);
        }
    }

    [Fact]
    public void MinutesApartOnlyEqualDosesAndRatesAreOne()
    {
        for (var steps = 1; steps <= 300; steps++)
        {
            var (size, next) = (Amount(steps), Amount(steps + 1));
            SameDose(size, size, exact: true).Should().BeTrue();
            SameDose(size, next, exact: true).Should().BeFalse();
            SameRate(size, size, exact: true).Should().BeTrue();
            SameRate(size, next, exact: true).Should().BeFalse();
        }
    }

    /// <summary>1.2 and 2.2 are a little over 1 apart as doubles, 0.4 and 1.4 a little under.</summary>
    [Theory]
    [InlineData(1.2, 2.2)]
    [InlineData(0.4, 1.4)]
    public void CarbsAndGlucoseExactlyTheToleranceApartAreOne(double a, double b)
    {
        DuplicateMatching.CriteriaMatch(
                RecordType.CarbIntake,
                MatchCriteriaMapper.From(new CarbIntakeEntity { Carbs = a }),
                MatchCriteriaMapper.From(new CarbIntakeEntity { Carbs = b }))
            .Should().BeTrue();
        DuplicateMatching.CriteriaMatch(
                RecordType.SensorGlucose,
                MatchCriteriaMapper.From(new SensorGlucoseEntity { Mgdl = a }),
                MatchCriteriaMapper.From(new SensorGlucoseEntity { Mgdl = b }))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("Site change, left arm", "Site  change,\nleft arm", true)]
    [InlineData("Site change, left arm", "site change, left arm", false)]
    public void NotesAreOneOnlyWhenTheyDifferInNothingButWhitespace(string first, string second, bool expected) =>
        DuplicateMatching.CriteriaMatch(
                RecordType.Note,
                MatchCriteriaMapper.From(new NoteEntity { Text = first }),
                MatchCriteriaMapper.From(new NoteEntity { Text = second }))
            .Should().Be(expected);
}
