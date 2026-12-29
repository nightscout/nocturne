using FluentAssertions;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

[Trait("Category", "Unit")]
public class ProfileStoreLimitsTests
{
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<ProfileStoreRow> Rows(int names, string? document) =>
        [.. Enumerable.Range(0, names).Select(i => new ProfileStoreRow(document ?? $"row {i}", document is not null, $"Profile {i}", At, false))];

    [Fact]
    public void ANewName_FitsUntilTheRowsWrittenOnTheirOwnHoldTheMost()
    {
        var written = new TherapySettings { ProfileName = "New" };

        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(Rows(ProfileStoreLimits.MaxStores - 1, null), written)).Should().NotThrow();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(Rows(ProfileStoreLimits.MaxStores, null), written))
            .Should().Throw<ConflictRefusedException>();
    }

    [Fact]
    public void ANewVersionOfAHeldName_AlwaysFits() =>
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            Rows(ProfileStoreLimits.MaxStores + 50, null), new TherapySettings { ProfileName = "Profile 3" })).Should().NotThrow();

    [Fact]
    public void ARenameOrAnEdit_FitsInAFullStore_ButNotInOneThatWasFullerAlready()
    {
        var stored = new TherapySettings { Id = Guid.NewGuid(), ProfileName = "Profile 3" };
        List<ProfileStoreRow> Full(int names) =>
            [.. Rows(names, null).Where(r => r.ProfileName != "Profile 3"), new(TherapySettings.DocumentIdOf(stored), false, "Profile 3", At, false)];
        var renamed = new TherapySettings { ProfileName = "New" };

        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(Full(ProfileStoreLimits.MaxStores), renamed, stored)).Should().NotThrow();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(Full(ProfileStoreLimits.MaxStores + 1), renamed, stored))
            .Should().Throw<ConflictRefusedException>();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            Full(ProfileStoreLimits.MaxStores + 1), new TherapySettings { ProfileName = "Profile 3" }, stored)).Should().NotThrow();
    }

    [Fact]
    public void ARowThatMovesBetweenADocumentAndTheRowsOnTheirOwn_IsCountedWhereItGoes()
    {
        var stored = new TherapySettings { Id = Guid.NewGuid(), ProfileName = "X", LegacyId = "document:X" };
        List<ProfileStoreRow> index = [.. Rows(ProfileStoreLimits.MaxStores, null), new("document", true, "X", At, false)];

        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(index, new TherapySettings { ProfileName = "X" }, stored))
            .Should().Throw<ConflictRefusedException>();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            [.. index, .. Rows(ProfileStoreLimits.MaxStores, "full")], new TherapySettings { ProfileName = "X", LegacyId = "full:X" }, stored))
            .Should().Throw<ConflictRefusedException>();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            index, new TherapySettings { ProfileName = "X", LegacyId = "document:X" }, stored)).Should().NotThrow();
    }

    private static List<Profile> Sharing(int documents, int stores, int entries)
    {
        var schedule = Enumerable.Range(0, entries).Select(_ => new TimeValue()).ToList();
        var store = Enumerable.Range(0, stores).ToDictionary(i => $"{i}", _ => new ProfileData
        {
            Basal = schedule, CarbRatio = schedule, Sens = schedule, TargetLow = schedule, TargetHigh = schedule,
        });
        return [.. Enumerable.Range(0, documents).Select(_ => new Profile { Store = store })];
    }

    [Fact]
    public void TenDocumentsOfTheLargestSize_AlwaysFitInOneAnswer() =>
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRepeated(
            Sharing(10, ProfileStoreLimits.MaxStores, ScheduleEntryTime.MaxEntries))).Should().NotThrow();

    [Fact]
    public void OnlyWhatDocumentsRepeat_IsCounted()
    {
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRepeated(Sharing(100, 100, 100))).Should().Throw<InputRefusedException>();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRepeated(
            Enumerable.Range(0, 100).SelectMany(_ => Sharing(1, 100, 100)))).Should().NotThrow();
    }

    [Fact]
    public void AnUploadedDocument_IsCountedApart()
    {
        var index = Rows(ProfileStoreLimits.MaxStores, "document");

        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(index, new TherapySettings { ProfileName = "New" })).Should().NotThrow();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            index, new TherapySettings { ProfileName = "New", LegacyId = "document:New" })).Should().Throw<ConflictRefusedException>();
        FluentActions.Invoking(() => ProfileStoreLimits.CheckRoomFor(
            index, new TherapySettings { ProfileName = "New", LegacyId = "another:New" })).Should().NotThrow();
    }

    [Fact]
    public void ADocumentSentToBeDeleted_IsNeverRefused() =>
        ProfileStoreLimits.RefusalOf(new Profile
        {
            IsValid = false,
            Store = Enumerable.Range(0, ProfileStoreLimits.MaxStores + 1).ToDictionary(i => $"{i}", _ => new ProfileData()),
        }).Should().BeNull();

    [Fact]
    public void TheProfilesOfPastSwitches_AreNotCounted() =>
        ProfileStoreLimits.RefusalOf(new Profile
        {
            Store = Enumerable.Range(0, 2_000).ToDictionary(i => $"Default@@@@@{i}", _ => new ProfileData()),
        }).Should().BeNull();

    [Theory]
    [InlineData(ScheduleEntryTime.MaxEntries, true)]
    [InlineData(ScheduleEntryTime.MaxEntries + 1, false)]
    public void ASchedule_IsValidUpToTheMostTimeBlocks(int entries, bool valid)
    {
        List<ScheduleEntry> values = [.. Enumerable.Range(0, entries).Select(i => new ScheduleEntry { TimeAsSeconds = i, Value = 1 })];

        new BasalScheduleValidator().Validate(new BasalSchedule { Timestamp = At, Entries = values }).IsValid.Should().Be(valid);
        new CarbRatioScheduleValidator().Validate(new CarbRatioSchedule { Timestamp = At, Entries = values }).IsValid.Should().Be(valid);
        new SensitivityScheduleValidator().Validate(new SensitivitySchedule { Timestamp = At, Entries = values }).IsValid.Should().Be(valid);
        new TargetRangeScheduleValidator().Validate(new TargetRangeSchedule
        {
            Timestamp = At,
            Entries = [.. values.Select(v => new TargetRangeEntry { TimeAsSeconds = v.TimeAsSeconds, Low = 90, High = 110 })],
        }).IsValid.Should().Be(valid);
    }

    [Theory]
    [InlineData(ScheduleEntryTime.MaxEntries, false)]
    [InlineData(ScheduleEntryTime.MaxEntries + 1, true)]
    public void ATypedSchedule_HasTheSameLimit(int entries, bool refused)
    {
        var typed = Enumerable.Range(0, entries)
            .Select(i => new TherapyEntryInput($"{i / 60:00}:{i % 60:00}", 1)).ToList();

        var read = () => ScheduleInput.Basal(typed, allowZero: false);

        if (refused)
            read.Should().Throw<InputRefusedException>();
        else
            read.Should().NotThrow();
    }
}
