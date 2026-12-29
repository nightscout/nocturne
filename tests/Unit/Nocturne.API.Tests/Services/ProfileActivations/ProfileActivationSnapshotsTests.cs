using FluentAssertions;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

[Trait("Category", "Unit")]
public class ProfileActivationSnapshotsTests
{
    private static string Json(string units, double sens, double low, double high, double sens2 = 0) =>
        $$"""
        {"units":"{{units}}","dia":5,"basal":[{"time":"00:00","value":0.8}],"carbratio":[{"time":"00:00","value":9.1}],
         "sens":[{"time":"00:00","value":{{sens}}}{{(sens2 > 0 ? $$""",{"time":"06:00","value":{{sens2}}}""" : "")}}],
         "target_low":[{"time":"00:00","value":{{low}}}],"target_high":[{"time":"00:00","value":{{high}}}]}
        """;

    private static (double Low, double High, double[] Isf) Read(string json)
    {
        var snapshot = ProfileActivationSnapshots.From(json, null)!;
        var target = snapshot.Targets!.Single();
        return (target.Low, target.High, snapshot.Sensitivity!.Select(s => s.Value).ToArray());
    }

    [Fact]
    public void AMmolProfile_IsConvertedOnce()
    {
        Read(Json("mmol", 3.5, 5.0, 5.5)).Should().BeEquivalentTo((90.0, 99.0, new[] { 63.0 }));
    }

    [Theory]
    [InlineData("mmol")]
    [InlineData("mmol/L")]
    public void MmolLabelledMgdlTargets_AreNotConvertedAgain(string units)
    {
        var (low, high, _) = Read(Json(units, 3.5, 90, 99));

        (low, high).Should().Be((90.0, 99.0));
    }

    [Fact]
    public void TargetsAlreadyConvertedOnceMore_AreUndoneToTheirOriginalValues()
    {
        var (low, high, _) = Read(Json("mmol", 3.5, 1622, 1784));

        (low, high).Should().Be((90.0, 99.0));
    }

    [Fact]
    public void ReSendingTheSameSwitch_BuildsTheSameSnapshot()
    {
        var json = Json("mmol", 3.5, 90, 99);

        Read(json).Should().BeEquivalentTo(Read(json));
    }

    [Theory]
    [InlineData(5.0, 90.0)]
    [InlineData(23.0, 414.0)]
    [InlineData(25.0, 450.0)]
    [InlineData(63.0, 1135.0)]
    public void TheIsf_IsConvertedAsUploaded_WhateverTheTargets(double isfMmol, double isfMgdl)
    {
        Read(Json("mmol", isfMmol, 90, 99)).Isf.Should().Equal(isfMgdl);
        Read(Json("mmol", isfMmol, 5.0, 5.5)).Isf.Should().Equal(isfMgdl);
    }

    [Fact]
    public void TargetsThatAreNotAConversionItCanUndo_AreLeftAsBuilt()
    {
        Read(Json("mmol", 3.5, 90.5, 99.5)).Low.Should().Be(1631);
    }

    [Fact]
    public void TargetListsThatStartAtDifferentTimes_AreReadEachOnItsOwn()
    {
        var snapshot = ProfileActivationSnapshots.From(
            """
            {"units":"mg/dl","target_low":[{"time":"00:00","value":80},{"time":"06:00","value":90}],
             "target_high":[{"time":"00:00","value":120},{"time":"22:00","value":140}]}
            """, null)!;

        snapshot.Targets!.Select(t => (t.TimeAsSeconds, t.Low, t.High)).Should().Equal(
            (0, 80, 120), (21600, 90, 120), (79200, 90, 140));
    }

    [Fact]
    public void AMgdlProfile_IsLeftAsUploaded()
    {
        Read(Json("mg/dl", 1135, 1622, 1784)).Should().BeEquivalentTo((1622.0, 1784.0, new[] { 1135.0 }));
    }

    [Theory]
    [InlineData("""{"units":"mg/dl","basal":[{"time":"00:00","value":0.8}]}""")]
    [InlineData("""{"units":"mg/dl","dia":null,"basal":[{"time":"00:00","value":0.8}]}""")]
    public void AProfileWithoutADia_BuildsASnapshotWithoutOne(string json)
    {
        ProfileActivationSnapshots.From(json, null)!.Dia.Should().BeNull();
    }

    [Fact]
    public void ADiaTheProfileSets_IsKept()
    {
        ProfileActivationSnapshots.From("""{"units":"mg/dl","dia":3,"basal":[{"time":"00:00","value":0.8}]}""", null)!
            .Dia.Should().Be(3);
    }

    [Fact]
    public void EachSetting_IsReadFromItsOwnField_AndOneThatIsNotSentStaysUnset()
    {
        var snapshot = ProfileActivationSnapshots.From(Json("mg/dl", 50, 90, 99), null)!;
        var full = ProfileActivationSnapshots.From(
            """{"units":"mg/dl","carbs_hr":25,"timezone":"Australia/Sydney","basal":[{"time":"00:00","value":0.8}]}""", null)!;

        snapshot.Basal!.Single().Value.Should().Be(0.8);
        snapshot.CarbRatio!.Single().Value.Should().Be(9.1);
        snapshot.CarbsHr.Should().BeNull();
        snapshot.Timezone.Should().BeNull();
        (full.CarbsHr, full.Timezone).Should().Be((25, "Australia/Sydney"));
    }

    [Fact]
    public void SnapshotsDiffer_WhenAnyScheduleDoes()
    {
        ProfileActivationSnapshot With(Action<ProfileActivationSnapshot>? change = null)
        {
            var snapshot = ProfileActivationSnapshots.From(Json("mg/dl", 50, 90, 99), null)!;
            change?.Invoke(snapshot);
            return snapshot;
        }
        bool Differ(Action<ProfileActivationSnapshot>? change = null) => ProfileActivationSnapshots.SchedulesDiffer(With(), With(change));

        Differ().Should().BeFalse();
        Differ(s => s.Dia = 9).Should().BeFalse("it is no schedule");
        Differ(s => s.Basal!.Single().Value = 1).Should().BeTrue();
        Differ(s => s.CarbRatio!.Single().Value = 1).Should().BeTrue();
        Differ(s => s.Sensitivity!.Single().Value = 1).Should().BeTrue();
        Differ(s => s.Targets!.Single().Low = 80).Should().BeTrue();
        Differ(s => s.Targets!.Single().High = 100).Should().BeTrue();
        Differ(s => s.Targets!.Single().Time = "06:00").Should().BeTrue();
        Differ(s => s.CarbRatio!.Single().Time = "06:00").Should().BeTrue();
    }

    [Theory]
    [InlineData(Nocturne.Core.Models.V4.ScheduleEntryTime.MaxEntries, true)]
    [InlineData(Nocturne.Core.Models.V4.ScheduleEntryTime.MaxEntries + 1, false)]
    public void AScheduleLongerThanAnyProfiles_IsNotKept(int entries, bool kept)
    {
        var basal = string.Join(',', Enumerable.Range(0, entries)
            .Select(i => $$"""{"time":"{{i / 60:00}}:{{i % 60:00}}","value":0.8}"""));

        (ProfileActivationSnapshots.From($$"""{"units":"mg/dl","basal":[{{basal}}]}""", null) is not null).Should().Be(kept);
    }
}
