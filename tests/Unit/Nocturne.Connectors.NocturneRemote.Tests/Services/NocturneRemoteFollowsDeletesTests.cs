using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>What the remote deletes goes from the mirror, and nothing else does.</summary>
[Trait("Category", "Unit")]
public class NocturneRemoteFollowsDeletesTests
{
    private const int PageSize = 50;
    private static readonly DateTime Now = new(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Boluses = NocturneRemoteConstants.Boluses;

    public static TheoryData<SyncDataType, string> Followed => new()
    {
        { SyncDataType.Glucose, NocturneRemoteConstants.SensorGlucose },
        { SyncDataType.ManualBG, NocturneRemoteConstants.BGChecks },
        { SyncDataType.Boluses, NocturneRemoteConstants.Boluses },
        { SyncDataType.TempBasals, NocturneRemoteConstants.TempBasals },
        { SyncDataType.BasalInjections, NocturneRemoteConstants.BasalInjections },
        { SyncDataType.CarbIntake, NocturneRemoteConstants.CarbIntake },
        { SyncDataType.BolusCalculations, NocturneRemoteConstants.BolusCalculations },
        { SyncDataType.Notes, NocturneRemoteConstants.Notes },
        { SyncDataType.DeviceEvents, NocturneRemoteConstants.DeviceEvents },
    };

    [Theory]
    [MemberData(nameof(Followed))]
    public async Task ARecordDeletedOnTheRemote_GoesFromTheMirror(SyncDataType type, string endpoint)
    {
        var mirror = new Mirror(endpoint);
        mirror.Both(Now.AddHours(-9));
        var deleted = mirror.OnlyHere(Now.AddHours(-5));
        mirror.Both(Now.AddHours(-1));

        (await mirror.SyncAsync(type)).Success.Should().BeTrue();

        mirror.Deleted.Should().Equal(deleted);
    }

    [Fact]
    public async Task TheNewestRecord_AndTwoAtOneTime_AreFollowedToo()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var twin = mirror.OnlyHere(Now.AddHours(-9));
        var newest = mirror.OnlyHere(Now.AddMinutes(-1));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEquivalentTo([twin, newest]);
    }

    /// <summary>An edit there can store a new record at the old time, which lies below where the crawl resumes.</summary>
    [Fact]
    public async Task ARecordThatReplacesADeletedOne_IsStored_AfterTheDelete()
    {
        var mirror = new Mirror(NocturneRemoteConstants.CarbIntake);
        mirror.Both(Now.AddHours(-20));
        var old = mirror.OnlyHere(Now.AddHours(-10));
        var replacement = mirror.OnlyThere(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.CarbIntake);

        mirror.Log.Should().ContainInOrder($"delete {old}", $"publish {replacement}");
    }

    /// <summary>A record the comparison stores is prepared apart from those of the crawl.</summary>
    [Fact]
    public async Task ARecordStoredInPlaceOfADeletedOne_RefersToTheCopyOfItsDevice()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        mirror.OnlyHere(Now.AddHours(-10));
        var replacement = mirror.OnlyThere(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Published.OfType<Bolus>().Where(bolus => bolus.LegacyId == replacement)
            .Should().ContainSingle().Which.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(FakeRemote.Pump));
    }

    [Fact]
    public async Task ARecordAPersonDeletedHere_IsNotStoredAgain()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        mirror.DeletedByPerson(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Where(entry => entry.StartsWith("publish", StringComparison.Ordinal))
            .Should().OnlyContain(entry => mirror.IsShared(entry));
    }

    [Fact]
    public async Task ARecordAPersonEditedHere_Stays_AndIsNotAskedFor()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var edited = mirror.OnlyHere(Now.AddHours(-5), edited: true);

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().NotContain(edited);
    }

    /// <summary>Of the glucose streams the remote shows one, and which one can change.</summary>
    [Fact]
    public async Task AReadingTheRemoteHasButDoesNotList_Stays_AndIsAskedForAgainOnlyHoursLater()
    {
        var mirror = new Mirror(NocturneRemoteConstants.SensorGlucose);
        mirror.Both(Now.AddHours(-9));
        var hidden = mirror.Hidden(Now.AddHours(-5));
        mirror.Both(Now.AddHours(-5));

        await mirror.SyncAsync(SyncDataType.Glucose);
        mirror.Time.Advance(TimeSpan.FromHours(2));
        await mirror.SyncAsync(SyncDataType.Glucose);
        mirror.Remote.Lookups.Count(id => id == hidden).Should().Be(1);

        mirror.Time.Advance(TimeSpan.FromHours(5));
        await mirror.SyncAsync(SyncDataType.Glucose);

        mirror.Remote.Lookups.Count(id => id == hidden).Should().Be(2);
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>The remote shows one of two sources' records of a dose. When it changes which, the mirror would count both.</summary>
    [Fact]
    public async Task ADoseTheRemoteShowsAnotherCopyOf_IsReplacedByThatCopy()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        var hidden = mirror.Hidden(Now.AddHours(-5));
        var shown = mirror.OnlyThere(Now.AddHours(-5).AddMinutes(1));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().ContainInOrder($"delete {hidden}", $"publish {shown}");
    }

    [Fact]
    public async Task ADoseTheRemoteMoved_IsCorrected_AndStays()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-30));
        var moved = mirror.Both(Now.AddHours(-10));
        mirror.Remote.Records[moved] = Now.AddDays(-40);

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
        mirror.Log.Should().Contain($"correct {moved}");
    }

    /// <summary>What the remote now says of a stored record is handed to the store, which leaves a person's edits alone.</summary>
    [Fact]
    public async Task TheListedRecords_AreGivenToTheStore_AsCorrections()
    {
        var mirror = new Mirror(Boluses);
        var old = mirror.Both(Now.AddDays(-20));
        var recent = mirror.Both(Now.AddDays(-2));

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().Contain([$"correct {old}", $"correct {recent}"]);
        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Clear();
        mirror.Time.Advance(TimeSpan.FromMinutes(59));
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().NotContain(e => e.StartsWith("correct", StringComparison.Ordinal), "an hour has not passed");

        mirror.Time.Advance(TimeSpan.FromMinutes(1));
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().Contain($"correct {recent}").And.NotContain($"correct {old}", "the month is compared once a day");

        mirror.Time.Advance(TimeSpan.FromDays(1));
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().Contain($"correct {old}");
    }

    /// <summary>The replacement of a record a person edited or deleted here has its time, and would count beside or against it.</summary>
    [Theory]
    [InlineData(-10, true)]
    [InlineData(-10, false)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public async Task ARecordThatReplacesOneAPersonChanged_IsNotStored(int hours, bool edited)
    {
        var mirror = new Mirror(NocturneRemoteConstants.CarbIntake);
        mirror.Both(Now.AddHours(-20));
        var at = Now.AddHours(hours);
        if (edited)
            mirror.OnlyHere(at, edited: true);
        else
            mirror.DeletedHere(at);
        var replacement = mirror.OnlyThere(at);
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.CarbIntake);

        mirror.Log.Should().NotContain($"publish {replacement}");
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The remote shows the pump's copy of a dose a person changed here, a few minutes from it, and the mirror would count
    /// both, or the deleted dose again. A third dose near them is not theirs.
    /// </summary>
    [Theory]
    [InlineData(-300, true)]
    [InlineData(-300, false)]
    [InlineData(-9, true)]
    public async Task TheCopyShownOfADoseAPersonChanged_IsNotStored(int minutes, bool edited)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        var at = Now.AddMinutes(minutes);
        var changed = mirror.OnlyThere(at);
        mirror.Remote.Hidden.Add(changed);
        if (edited)
            mirror.OnlyHere(at, edited: true, id: changed);
        else
            mirror.DeletedHere(at, changed);
        var shown = mirror.OnlyThere(at.AddMinutes(1));
        var other = mirror.OnlyThere(at.AddMinutes(8));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().NotContain($"publish {shown}").And.Contain($"publish {other}");
    }

    /// <summary>
    /// The marks of the doses and notes do not name every edit, so a crawl that reads such a record again would write over one. Its
    /// temp basal is still at the remote, so the sweep of the page does not take it.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Glucose, NocturneRemoteConstants.SensorGlucose, false)]
    [InlineData(SyncDataType.TempBasals, NocturneRemoteConstants.TempBasals, true)]
    [InlineData(SyncDataType.BasalInjections, NocturneRemoteConstants.BasalInjections, true)]
    [InlineData(SyncDataType.Notes, NocturneRemoteConstants.Notes, true)]
    [InlineData(SyncDataType.Boluses, NocturneRemoteConstants.Boluses, false)]
    public async Task ACrawlOfAnOldRange_LeavesWholeWhatAPersonEdited_WhereTheMarksCanLackAnEdit(
        SyncDataType type, string endpoint, bool leftWhole)
    {
        var mirror = new Mirror(endpoint);
        var untouched = mirror.Both(Now.AddDays(-100).AddHours(-1));
        var edited = mirror.OnlyThere(Now.AddDays(-100));
        mirror.OnlyHere(Now.AddDays(-100), edited: true, id: edited);
        var last = mirror.Both(Now.AddDays(-100).AddHours(1));

        (await mirror.SyncAsync(type, new SyncRequest { From = Now.AddDays(-101), To = Now.AddDays(-99) })).Success.Should().BeTrue();

        mirror.Log.Should().Contain($"publish {untouched}").And.Contain($"publish {last}");
        mirror.Log.Contains($"publish {edited}").Should().Be(!leftWhole);
        if (type == SyncDataType.TempBasals)
            mirror.KeptFromTheSweep.Should().Contain(edited);
    }

    /// <summary>A record a person edited here that the remote lists elsewhere, such as on the next page, has no replacement.</summary>
    [Fact]
    public async Task ADoseAtTheTimeOfAnEditedOneTheRemoteStillLists_IsStored()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        var edited = mirror.OnlyThere(Now.AddDays(-5));
        mirror.OnlyHere(Now.AddMinutes(-2), edited: true, id: edited);
        var added = mirror.OnlyThere(Now.AddMinutes(-2));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().Contain($"publish {added}");
    }

    /// <summary>The copy shown of the oldest record compared can be older than it. The dose never goes without its copy.</summary>
    [Theory]
    [InlineData(-9, true)]
    [InlineData(9, true)]
    [InlineData(-11, false)]
    public async Task ADoseGoes_OnlyWithTheCopyTheRemoteShowsOfIt(int minutes, bool replaced)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-60));
        var hidden = mirror.Hidden(Now.AddDays(-29));
        var shown = mirror.OnlyThere(Now.AddDays(-29).AddMinutes(minutes));

        await mirror.SyncAsync(SyncDataType.Boluses);

        if (replaced)
            mirror.Log.Should().Contain([$"delete {hidden}", $"publish {shown}"]);
        else
            mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>The copy shown of a dose is the nearest one. A second dose beside it is not its copy.</summary>
    [Fact]
    public async Task ADoseWhoseCopyIsNotHere_Stays_ThoughAnotherDoseIsNear()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-99));
        mirror.Hidden(Now.AddDays(-90).AddSeconds(-30));
        mirror.OnlyThere(Now.AddDays(-90).AddSeconds(30));
        mirror.Both(Now.AddDays(-90).AddMinutes(-5));
        mirror.Both(Now.AddDays(-1));

        await mirror.SyncAsync(SyncDataType.Boluses, new SyncRequest
        {
            DataTypes = [SyncDataType.Boluses],
            From = Now.AddDays(-100),
            To = Now.AddDays(-90),
        });

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>The mirror already holds the copy the remote shows, so a late dose near it is a dose of its own.</summary>
    [Fact]
    public async Task ALateDoseNearOneAPersonDeleted_IsStored_WhenTheCopyOfThatIsHere()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-3));
        var at = Now.AddDays(-2);
        var deleted = mirror.OnlyThere(at);
        mirror.Remote.Hidden.Add(deleted);
        mirror.DeletedHere(at, deleted);
        mirror.Both(at.AddMinutes(1));
        var late = mirror.OnlyThere(at.AddMinutes(8));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().Contain($"publish {late}");
    }

    /// <summary>What stands for a dose may be left out for a third record in doubt. The dose then stays, and counts once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseStays_WhileItsCopyIsLeftOut(bool hidden)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-3));
        var at = Now.AddDays(-2);
        var dose = hidden ? mirror.Hidden(at) : mirror.OnlyHere(at);
        var copy = mirror.OnlyThere(hidden ? at.AddMinutes(1) : at);
        mirror.Remote.Failing[mirror.OnlyHere(at.AddMinutes(9))] = HttpStatusCode.InternalServerError;
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().NotContain($"publish {copy}").And.NotContain($"delete {dose}");

        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Log.Should().ContainInOrder($"delete {dose}", $"publish {copy}");
    }

    /// <summary>One record the remote cannot answer for keeps only itself and what may stand in its place.</summary>
    [Fact]
    public async Task ALookupThatFails_LeavesTheOtherRecordsToBeSettled()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        mirror.Remote.Failing[mirror.OnlyHere(Now.AddHours(-10))] = HttpStatusCode.InternalServerError;
        var gone = mirror.OnlyHere(Now.AddHours(-5));
        var added = mirror.OnlyThere(Now.AddHours(-5));
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(gone);
        mirror.Log.Should().Contain($"publish {added}");
    }

    /// <summary>With the old record in doubt, the one in its place would count beside it.</summary>
    [Fact]
    public async Task WhileALookupFails_NothingIsStoredInPlaceOfTheRecord()
    {
        var mirror = new Mirror(NocturneRemoteConstants.CarbIntake);
        mirror.Both(Now.AddHours(-20));
        var old = mirror.OnlyHere(Now.AddHours(-10));
        var replacement = mirror.OnlyThere(Now.AddHours(-10));
        mirror.Both(Now.AddMinutes(-5));
        mirror.Remote.Failing[old] = HttpStatusCode.BadGateway;

        (await mirror.SyncAsync(SyncDataType.CarbIntake)).Success.Should().BeTrue();
        mirror.Log.Should().NotContain($"publish {replacement}").And.NotContain($"delete {old}");

        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.CarbIntake);
        mirror.Log.Should().ContainInOrder($"delete {old}", $"publish {replacement}");
    }

    /// <summary>
    /// The remote shows another source's copy at the time a dose had before a person moved it here by hours, and both would
    /// count. A new dose at the time it was moved to is another one.
    /// </summary>
    [Fact]
    public async Task TheCopyShownOfADoseAPersonMovedFarHere_IsNotStored()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        var moved = mirror.Hidden(Now.AddHours(-8));
        mirror.MovedHere(moved, from: Now.AddHours(-8), to: Now.AddHours(-3));
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Remote.Lookups.Should().BeEmpty();

        var copy = mirror.OnlyThere(Now.AddHours(-8).AddMinutes(1));
        var other = mirror.OnlyThere(Now.AddHours(-3));
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().Contain($"publish {other}").And.NotContain($"publish {copy}");
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>An edit there can store a new record at the old time, which a person's move here must not bring back.</summary>
    [Fact]
    public async Task TheReplacementOfADoseAPersonMovedFarHere_IsNotStored()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        mirror.MovedHere(Guid.CreateVersion7().ToString(), from: Now.AddHours(-8), to: Now.AddHours(-3));
        var replacement = mirror.OnlyThere(Now.AddHours(-8));
        var other = mirror.OnlyThere(Now.AddHours(-3));
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().NotContain($"publish {replacement}").And.Contain($"publish {other}");
    }

    /// <summary>A small dose can be nearer to a changed one than the copy the remote shows of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCopyShownOfADose_IsTheNearestOfItsAmount(bool changedHere)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        var at = Now.AddHours(-5);
        var dose = mirror.Hidden(at);
        if (changedHere)
            mirror.OnlyHere(at, edited: true, id: dose);
        var small = mirror.OnlyThere(at.AddMinutes(1));
        var copy = mirror.OnlyThere(at.AddMinutes(4));
        mirror.Remote.Insulin[dose] = 5;
        mirror.Remote.Insulin[small] = 0.3;
        mirror.Remote.Insulin[copy] = 5.04;
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().Contain($"publish {small}");
        mirror.Log.Contains($"publish {copy}").Should().Be(!changedHere);
        mirror.Deleted.Should().Equal(changedHere ? [] : [dose]);
    }

    /// <summary>The remote joins no doses of different amounts, so the one near it is not its copy.</summary>
    [Fact]
    public async Task ADoseIsNotReplacedByOneOfAnotherAmount()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-20));
        var dose = mirror.Hidden(Now.AddHours(-5));
        mirror.Remote.Insulin[dose] = 5;
        mirror.Remote.Insulin[mirror.OnlyThere(Now.AddHours(-5).AddMinutes(1))] = 0.3;
        mirror.Both(Now.AddMinutes(-3));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A record the store does not take is not sent to it at each comparison.</summary>
    [Fact]
    public async Task ARecordTheStoreRefuses_IsSentAgainOnlyHoursLater()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-30));
        var refused = mirror.OnlyThere(Now.AddHours(-20));
        mirror.Refused.Add(refused);
        mirror.Both(Now.AddHours(-1));

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Time.Advance(TimeSpan.FromHours(2));
        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Count(e => e == $"publish {refused}").Should().Be(1);
    }

    /// <summary>A limited credential is answered 404 for every record older than its window, also for those that exist.</summary>
    [Fact]
    public async Task ACredentialLimitedTo24Hours_DeletesOnlyWhatItWouldSee()
    {
        var mirror = new Mirror(Boluses) { Remote = { VisibleFrom = Now.AddHours(-24) } };
        mirror.Both(Now.AddDays(-30));
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-20));
        var deleted = mirror.OnlyHere(Now.AddHours(-5));

        for (var i = 0; i < 5; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>The address may name another instance now, with records of its own at the same times.</summary>
    [Fact]
    public async Task AnotherInstanceAtTheAddress_DeletesNothing()
    {
        var mirror = new Mirror(Boluses);
        foreach (var hours in new[] { 200, 30, 20, 10 })
        {
            mirror.OnlyHere(Now.AddHours(-hours));
            mirror.OnlyThere(Now.AddHours(-hours).AddMinutes(1));
        }

        for (var i = 0; i < 3; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>What was followed before the address changed is older than all that both hold since.</summary>
    [Fact]
    public async Task TheHistoryFromAnInstanceFollowedBefore_Stays()
    {
        var mirror = new Mirror(Boluses);
        mirror.OnlyHere(Now.AddDays(-40));
        mirror.OnlyHere(Now.AddHours(-12));
        var other = mirror.OnlyThere(Now.AddDays(-39));
        mirror.Both(Now.AddHours(-6));
        var deleted = mirror.OnlyHere(Now.AddHours(-3));

        for (var i = 0; i < 3; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(deleted);
        mirror.Log.Should().NotContain($"publish {other}");
    }

    /// <summary>With all of a day deleted, only an older record shows that the remote would serve that day.</summary>
    [Fact]
    public async Task WhenEveryRecordOfTheDayIsGone_AnOlderSharedOneSettlesThem()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-3));
        string[] gone = [mirror.OnlyHere(Now.AddHours(-8)), mirror.OnlyHere(Now.AddHours(-2))];

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEquivalentTo(gone);
    }

    [Fact]
    public async Task ARemoteWhoseReadByIdFindsNothing_DeletesNothing()
    {
        var mirror = new Mirror(Boluses) { Remote = { LookupStatus = HttpStatusCode.NotFound } };
        mirror.Both(Now.AddHours(-9));
        mirror.OnlyHere(Now.AddHours(-5));

        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A proxy can start to answer 404 for everything between one lookup and the next.</summary>
    [Fact]
    public async Task ARemoteThatStopsFindingWhatItHas_DeletesNothing()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        mirror.OnlyHere(Now.AddHours(-5));
        mirror.Remote.LookupsAnswered = 1;

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ALookupThatFails_DeletesNothing_AndLeavesTheSyncAlone(HttpStatusCode status)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-9));
        mirror.Remote.Failing[mirror.OnlyHere(Now.AddHours(-5))] = status;

        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A remote restored from an old backup lacks many records. None goes, the card says so until few are missing.</summary>
    [Fact]
    public async Task MoreMissingThanTheLimit_DeletesNone_AndSaysSo()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddHours(-23));
        var missing = Enumerable.Range(0, NocturneRemoteConnectorService.MaxDeletes + 1)
            .Select(i => mirror.OnlyHere(Now.AddMinutes(-10 * i - 1))).ToList();
        var replacement = mirror.OnlyThere(Now.AddMinutes(-15));
        var late = mirror.OnlyThere(Now.AddHours(-20));

        for (var i = 0; i < 2; i++)
        {
            var held = await mirror.SyncAsync(SyncDataType.Boluses);
            held.Success.Should().BeFalse();
            held.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        }

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().BeEmpty();
        mirror.Log.Should().NotContain($"publish {replacement}").And.Contain($"publish {late}");

        mirror.Remote.Records[missing[0]] = Now.AddMinutes(-1);
        mirror.Time.Advance(TimeSpan.FromDays(1));
        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();
        mirror.Deleted.Should().BeEquivalentTo(missing[1..]);
    }

    /// <summary>The records of three days are a part of the month's, so they wait with it.</summary>
    [Fact]
    public async Task WhileTheMonthLacksTooMany_TheHourlyComparisonDeletesNone()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-29));
        for (var i = 0; i < NocturneRemoteConnectorService.MaxDeletes; i++)
            mirror.OnlyHere(Now.AddDays(-20).AddMinutes(-i));
        mirror.OnlyHere(Now.AddDays(-1));
        mirror.Both(Now.AddHours(-2));

        for (var hour = 0; hour < 3; hour++)
        {
            (await mirror.SyncAsync(SyncDataType.Boluses)).Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>The type left out can be the one that lacks them. One that never answers does not hold the others for good.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMonthThatDidNotCompareEveryType_EndsAHoldOnlyAWeekLater(bool answersLater)
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.Notes] };
        mirror.Both(Now.AddDays(-29));
        var gone = mirror.OnlyHere(Now.AddDays(-1));
        mirror.Both(Now.AddHours(-2));
        mirror.Holds("DeletesHeldMonth");
        mirror.Remote.FailingLists.Add(NocturneRemoteConstants.Notes);

        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.IsHeld("DeletesHeldMonth").Should().BeTrue();
        mirror.Deleted.Should().BeEmpty();

        if (answersLater)
            mirror.Remote.FailingLists.Clear();
        mirror.Time.Advance(TimeSpan.FromDays(answersLater ? 1 : 7));
        await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.IsHeld("DeletesHeldMonth").Should().BeFalse();
        mirror.Deleted.Should().Equal(gone);
    }

    /// <summary>The hours that hold may see only the types that lack few. The history waits with them.</summary>
    [Fact]
    public async Task AnHourThatDidNotCompareEveryType_EndsNoHold()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.Notes] };
        mirror.Both(Now.AddDays(-29));
        var gone = mirror.OnlyHere(Now.AddDays(-1));
        mirror.Both(Now.AddHours(-2));
        mirror.Holds("DeletesHeldRecent");
        mirror.Holds("ComparedMonth");
        mirror.Remote.FailingLists.Add(NocturneRemoteConstants.Notes);

        for (var i = 0; i < 3; i++)
        {
            (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeFalse();
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().BeEmpty();
        mirror.IsHeld("DeletesHeldRecent").Should().BeTrue();

        mirror.Remote.FailingLists.Clear();
        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();
        mirror.Deleted.Should().Equal(gone);
    }

    /// <summary>The limit and the hold are for all types together, so a run for some of them neither deletes nor ends a hold.</summary>
    [Fact]
    public async Task ARunForSomeOfTheTypes_ComparesNothing()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.Notes] };
        mirror.Both(Now.AddHours(-9));
        mirror.OnlyHere(Now.AddHours(-5));

        await mirror.SyncAsync(SyncDataType.Boluses, new SyncRequest { DataTypes = [SyncDataType.Boluses] });

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A type the remote refuses, such as for a missing permission, does not hold up the others for good.</summary>
    [Fact]
    public async Task AHistory_WaitsADayForATypeThatFails_AndGoesOnWithoutIt()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.Notes] };
        mirror.Both(Now.AddDays(-60));
        var old = mirror.OnlyHere(Now.AddDays(-50));
        mirror.Both(Now.AddDays(-1));
        mirror.Remote.FailingLists.Add(NocturneRemoteConstants.Notes);

        for (var hour = 0; hour < 20; hour++)
        {
            await mirror.SyncAsync(SyncDataType.Boluses);
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().BeEmpty();
        for (var hour = 0; hour < 10; hour++)
        {
            await mirror.SyncAsync(SyncDataType.Boluses);
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().Equal(old);
    }

    /// <summary>A page the remote cannot serve is read again for a day. The other types then go on without that one.</summary>
    [Fact]
    public async Task AHistory_GoesOnWithoutATypeWhoseOldRecordsCannotBeListed()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.TempBasals] };
        mirror.HoldsToo<TempBasal>(SyncDataType.TempBasals, Now.AddDays(-50), Now.AddHours(-1));
        mirror.Both(Now.AddDays(-60));
        var old = mirror.OnlyHere(Now.AddDays(-50));
        mirror.Both(Now.AddDays(-1));
        mirror.Remote.FailingRanges.Add(NocturneRemoteConstants.TempBasals);

        for (var hour = 0; hour < 30; hour++)
        {
            await mirror.SyncAsync(SyncDataType.Boluses);
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().Equal(old);
        mirror.IsHeld("BolusesHistoryCompared").Should().BeTrue();
        mirror.IsHeld("TempBasalsHistoryCompared").Should().BeFalse();
    }

    /// <summary>A list that fails keeps the deletes of its own type only.</summary>
    [Fact]
    public async Task AMonth_IsComparedWithoutATypeWhoseRecordsCannotBeListed()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.TempBasals] };
        mirror.HoldsToo<TempBasal>(SyncDataType.TempBasals, Now.AddDays(-28), Now.AddHours(-1));
        mirror.Remote.FailingRanges.Add(NocturneRemoteConstants.TempBasals);
        mirror.Both(Now.AddDays(-29));
        var gone = mirror.OnlyHere(Now.AddDays(-20));
        mirror.Both(Now.AddDays(-1));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Deleted.Should().Equal(gone);
    }

    /// <summary>A range that ends between a dose and its copy leaves the dose, which goes when the copy is stored.</summary>
    [Fact]
    public async Task ADoseLeftForItsCopy_GoesWithTheNextComparison()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-5));
        var at = Now.AddDays(-1);
        var dose = mirror.Hidden(at.AddSeconds(-30));
        var copy = mirror.OnlyThere(at.AddSeconds(30));
        mirror.Both(Now.AddMinutes(-5));

        await mirror.SyncAsync(SyncDataType.Boluses, new SyncRequest { From = Now.AddDays(-6), To = at });
        mirror.Deleted.Should().BeEmpty();
        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Log.Should().ContainInOrder($"delete {dose}", $"publish {copy}");
    }

    /// <summary>The history is compared once, so a record the remote does not answer for is asked for again before that ends.</summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(40, false)]
    public async Task AHistory_AsksAgainForADay_WhenTheRemoteDoesNotAnswer(int hoursFailing, bool deleted)
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-60));
        var old = mirror.OnlyHere(Now.AddDays(-50));
        mirror.Both(Now.AddDays(-1));
        mirror.Remote.Failing[old] = HttpStatusCode.BadGateway;

        for (var hour = 0; hour < 50; hour++)
        {
            if (hour == hoursFailing)
                mirror.Remote.Failing.Clear();
            await mirror.SyncAsync(SyncDataType.Boluses);
            mirror.Time.Advance(TimeSpan.FromHours(1));
        }

        mirror.Deleted.Should().BeEquivalentTo(deleted ? [old] : Array.Empty<string>());
        mirror.IsHeld("BolusesHistoryCompared").Should().BeTrue();
    }

    /// <summary>What was deleted before the mirror compared is found once, a stretch a sync, and not looked for again.</summary>
    [Fact]
    public async Task ADeleteOfAnOldTreatment_IsFollowedOnce_AndThatOfAnOldReadingIsNot()
    {
        var mirror = new Mirror(Boluses);
        for (var day = 1; day <= 400; day++)
            mirror.Both(Now.AddDays(-day));
        var old = mirror.OnlyHere(Now.AddDays(-350).AddHours(1));

        for (var i = 0; i < 25; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().Equal(old);

        mirror.OnlyHere(Now.AddDays(-300).AddHours(1));
        mirror.Time.Advance(TimeSpan.FromDays(2));
        for (var i = 0; i < 25; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Deleted.Should().Equal(old);

        var glucose = new Mirror(NocturneRemoteConstants.SensorGlucose);
        glucose.Both(Now.AddDays(-60));
        glucose.OnlyHere(Now.AddDays(-50));
        glucose.Both(Now.AddDays(-1));
        for (var i = 0; i < 5; i++)
            await glucose.SyncAsync(SyncDataType.Glucose);
        glucose.Deleted.Should().BeEmpty();
    }

    /// <summary>The limit is on the whole history, though each sync compares a stretch of it that lacks fewer.</summary>
    [Fact]
    public async Task MoreMissingFromTheHistoryThanTheLimit_DeletesNone_AndSaysSo()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-300));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            mirror.OnlyHere(Now.AddDays(-40 - i));
        mirror.Both(Now.AddDays(-1));

        SyncResult last = new();
        for (var i = 0; i < 12; i++)
            last = await mirror.SyncAsync(SyncDataType.Boluses);

        last.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        mirror.Deleted.Should().BeEmpty();

        // A week later it is counted again, and stays held until that count is over.
        mirror.Remote.Restore(mirror);
        mirror.Time.Advance(TimeSpan.FromDays(7));
        (await mirror.SyncAsync(SyncDataType.Boluses)).Success.Should().BeFalse();
        for (var i = 0; i < 12; i++)
            last = await mirror.SyncAsync(SyncDataType.Boluses);
        last.Success.Should().BeTrue();
    }

    /// <summary>With no treatments to sync, nothing is left that could end the hold.</summary>
    [Fact]
    public async Task AHoldOnTheHistory_EndsWhenItsTypesAreSwitchedOff()
    {
        var mirror = new Mirror(NocturneRemoteConstants.SensorGlucose);
        mirror.Both(Now.AddHours(-3));
        mirror.Holds("DeletesHeldHistory");

        (await mirror.SyncAsync(SyncDataType.Glucose)).Success.Should().BeTrue();
    }

    /// <summary>A type that fails while the others are counted is counted before any delete, and the limit is for all deletes.</summary>
    [Fact]
    public async Task AHistory_IsCountedForEveryType_BeforeAnyDelete()
    {
        var mirror = new Mirror(Boluses) { AlsoOn = [SyncDataType.Notes] };
        mirror.Both(Now.AddDays(-300));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            mirror.OnlyHere(Now.AddDays(-40 - i));
        mirror.Both(Now.AddDays(-1));

        mirror.Remote.Unavailable = true;
        for (var i = 0; i < 4; i++)
            await mirror.SyncAsync(SyncDataType.Boluses);
        mirror.Remote.Unavailable = false;
        SyncResult last = new();
        for (var i = 0; i < 12; i++)
            last = await mirror.SyncAsync(SyncDataType.Boluses);

        last.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A person who asks for a range gets that range compared, and nothing outside it.</summary>
    [Fact]
    public async Task ARangedSync_ComparesItsRange()
    {
        var mirror = new Mirror(Boluses);
        mirror.Both(Now.AddDays(-120));
        mirror.OnlyHere(Now.AddDays(-110));
        mirror.Both(Now.AddDays(-99));
        var inside = mirror.OnlyHere(Now.AddDays(-95));
        mirror.OnlyHere(Now.AddDays(-80));
        mirror.Both(Now.AddDays(-1));

        await mirror.SyncAsync(SyncDataType.Boluses, new SyncRequest
        {
            DataTypes = [SyncDataType.Boluses],
            From = Now.AddDays(-100),
            To = Now.AddDays(-90),
        });

        mirror.Deleted.Should().Equal(inside);
    }

    [Fact]
    public async Task AFirstSync_ComparesNothing()
    {
        var mirror = new Mirror(Boluses);
        mirror.OnlyThere(Now.AddHours(-9));

        await mirror.SyncAsync(SyncDataType.Boluses);

        mirror.Remote.Lookups.Should().BeEmpty();
        mirror.Log.Should().NotContain(e => e.StartsWith("correct", StringComparison.Ordinal));
    }

    private sealed class Mirror : ICopiedRecords
    {
        private readonly Dictionary<string, CopiedRecord> _stored = [];
        private readonly Dictionary<string, DateTime> _deletedByPerson = [];
        private readonly InMemoryConnectorStateStore _state = new();
        private readonly RecordLookups _lookups = new();
        private readonly Type _held;
        private readonly List<(Type Type, CopiedRecord Record)> _heldToo = [];
        private readonly Dictionary<SyncDataType, DateTime?> _newestToo = [];

        /// <summary>The types switched on beside the one synced. The mirror holds nothing of them.</summary>
        public SyncDataType[] AlsoOn { get; init; } = [];

        public Mirror(string endpoint)
        {
            _held = endpoint switch
            {
                NocturneRemoteConstants.SensorGlucose => typeof(SensorGlucose),
                NocturneRemoteConstants.BGChecks => typeof(BGCheck),
                NocturneRemoteConstants.Boluses => typeof(Bolus),
                NocturneRemoteConstants.TempBasals => typeof(TempBasal),
                NocturneRemoteConstants.BasalInjections => typeof(BasalInjection),
                NocturneRemoteConstants.CarbIntake => typeof(CarbIntake),
                NocturneRemoteConstants.BolusCalculations => typeof(BolusCalculation),
                NocturneRemoteConstants.Notes => typeof(Note),
                NocturneRemoteConstants.DeviceEvents => typeof(DeviceEvent),
                _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
            };
            Remote = new FakeRemote(endpoint);
        }

        public FakeRemote Remote { get; }

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(Now));

        public List<string> Log { get; } = [];

        public List<IV4Record> Published { get; } = [];

        public List<string> Deleted => [.. Log.Where(e => e.StartsWith("delete ", StringComparison.Ordinal)).Select(e => e[7..])];

        public bool IsShared(string entry) => _stored.ContainsKey(entry[(entry.IndexOf(' ') + 1)..]);

        public string Both(DateTime at) => OnlyHere(at, id: OnlyThere(at));

        public string OnlyHere(DateTime at, bool edited = false, string? id = null)
        {
            id ??= Guid.CreateVersion7().ToString();
            _stored[id] = new CopiedRecord(id, at, edited);
            return id;
        }

        public string OnlyThere(DateTime at)
        {
            var id = Guid.CreateVersion7().ToString();
            Remote.Records[id] = at;
            return id;
        }

        public void DeletedByPerson(DateTime at) => _deletedByPerson[OnlyThere(at)] = at;

        /// <summary>A record a person deleted here and the remote no longer has.</summary>
        public void DeletedHere(DateTime at, string? id = null) => _deletedByPerson[id ?? Guid.CreateVersion7().ToString()] = at;

        /// <summary>Stored records of another type than the one the mirror is about.</summary>
        public void HoldsToo<T>(SyncDataType type, params DateTime[] times)
        {
            _newestToo[type] = times.Max();
            _heldToo.AddRange(times.OrderDescending().Select(at => (typeof(T), new CopiedRecord(Guid.CreateVersion7().ToString(), at, false))));
        }

        public void Holds(string key) => _state.Resume[key] = Time.GetUtcNow().UtcDateTime;

        public bool IsHeld(string key) => _state.Resume.ContainsKey(key);

        public IReadOnlyDictionary<string, CopiedRecord> Stored => _stored;

        /// <summary>A record both have, which the remote finds by id and does not list.</summary>
        public string Hidden(DateTime at)
        {
            var id = Both(at);
            Remote.Hidden.Add(id);
            return id;
        }

        /// <summary>The temp basals the publishes were told to leave though they are not in the batch.</summary>
        public HashSet<string> KeptFromTheSweep { get; } = [];

        private readonly Dictionary<string, DateTime> _moved = [];

        /// <summary>A person gives the record copied at <paramref name="from"/> the time <paramref name="to"/>.</summary>
        public void MovedHere(string id, DateTime from, DateTime to)
        {
            OnlyHere(to, edited: true, id: id);
            _moved[id] = from;
        }

        public Task<IReadOnlyDictionary<string, DateTime>> GetMovedByPersonAsync<T>(
            string source, DateTime storedSince, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(_moved);

        public Task<IReadOnlyList<CopiedRow>> GetRowsAsync(
            CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CopiedRow>>([]);

        public Task<IReadOnlyList<CopiedRow>> GetRowsChangedByPersonAsync(
            CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CopiedRow>>([]);

        public Task<IReadOnlySet<string>> GetHeldRowsAsync(
            CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public Task<int> DeleteRowsAsync(
            CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        /// <summary>Records the store does not take.</summary>
        public HashSet<string> Refused { get; } = [];

        public Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
            string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult<IReadOnlyList<CopiedRecord>>(typeof(T) != _held
                ? [.. _heldToo.Where(r => r.Type == typeof(T) && (notAfter is null || r.Record.At <= notAfter)).Select(r => r.Record)] :
                [.. _stored.Values.Where(r => notAfter is null || r.At <= notAfter).OrderByDescending(r => r.At).Take(limit)]);

        public Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync<T>(
            string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult<IReadOnlyDictionary<string, DateTime>>(
                _stored.Values.Where(r => r.EditedByPerson).Select(r => (Id: r.LegacyId, r.At))
                    .Concat(_deletedByPerson.Select(r => (Id: r.Key, At: r.Value)))
                    .Where(r => r.At >= from && r.At <= to)
                    .ToDictionary(r => r.Id, r => r.At));

        public Task<IReadOnlySet<string>> GetLeftWholeAsync<T>(
            IReadOnlyCollection<string> legacyIds, string source, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult<IReadOnlySet<string>>(
                legacyIds.Where(id => _stored.TryGetValue(id, out var record) && record.EditedByPerson).ToHashSet());

        public Task<bool> CorrectAsync<T>(
            IReadOnlyCollection<T> records, string source, CancellationToken cancellationToken = default)
            where T : class, IV4Record
        {
            foreach (var record in records)
            {
                Log.Add($"correct {record.LegacyId}");
                _stored[record.LegacyId!] = _stored[record.LegacyId!] with { At = record.Timestamp };
            }

            return Task.FromResult(true);
        }

        public Task<HeldLegacyIds> GetHeldAsync<T>(
            IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
            where T : class, IV4Record =>
            Task.FromResult(new HeldLegacyIds(
                legacyIds.Where(id => _stored.ContainsKey(id) || _deletedByPerson.ContainsKey(id)).ToHashSet(), _deletedByPerson.Keys.ToHashSet()));

        public Task<int> DeleteAsync<T>(
            string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
            where T : class, IV4Record
        {
            foreach (var id in legacyIds)
            {
                _stored.Remove(id).Should().BeTrue();
                Log.Add($"delete {id}");
            }

            return Task.FromResult(legacyIds.Count);
        }

        private Task<bool> StoreAsync(IEnumerable<IV4Record> records)
        {
            foreach (var record in records)
            {
                Log.Add($"publish {record.LegacyId}");
                Published.Add(record);
                if (!_deletedByPerson.ContainsKey(record.LegacyId!) && !Refused.Contains(record.LegacyId!))
                    _stored.TryAdd(record.LegacyId!, new CopiedRecord(record.LegacyId!, record.Timestamp, false));
            }

            return Task.FromResult(true);
        }

        public Task<SyncResult> SyncAsync(SyncDataType type, SyncRequest? request = null)
        {
            DateTime? newest = _stored.Count == 0 ? null : _stored.Values.Max(r => r.At);
            var glucose = new Mock<IGlucosePublisher>();
            glucose.Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            glucose.Setup(p => p.PublishSensorGlucoseAsync(It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<SensorGlucose> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var treatments = new Mock<ITreatmentPublisher>();
            treatments.SetReturnsDefault(Task.FromResult<MirroredRows?>(MirroredRows.None));
            treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<SyncDataType>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SyncDataType asked, string _, DateTime _, CancellationToken _) => asked == type ? newest : _newestToo.GetValueOrDefault(asked));
            treatments.Setup(p => p.PublishBolusesAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Bolus> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishCarbIntakesAsync(It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<CarbIntake> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishBGChecksAsync(It.IsAny<IEnumerable<BGCheck>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BGCheck> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishBasalInjectionsAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BasalInjection> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            treatments.Setup(p => p.PublishTempBasalsAsync(
                    It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                    It.IsAny<IReadOnlySet<string>?>(), It.IsAny<bool>(), It.IsAny<Func<string, SourcePosition?>?>(), It.IsAny<bool>()))
                .Returns((IEnumerable<TempBasal> records, string _, WriteOrigin _, CancellationToken _, IReadOnlySet<string>? kept, bool _,
                    Func<string, SourcePosition?>? _, bool _) =>
                {
                    KeptFromTheSweep.UnionWith(kept ?? new HashSet<string>());
                    return StoreAsync(records);
                });
            treatments.Setup(p => p.PublishBolusCalculationsAsync(It.IsAny<IEnumerable<BolusCalculation>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<BolusCalculation> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var metadata = new Mock<IMetadataPublisher>();
            metadata.Setup(p => p.PublishNotesAsync(It.IsAny<IEnumerable<Note>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Note> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            var device = new Mock<IDevicePublisher>();
            device.SetReturnsDefault(Task.FromResult<MirroredRows?>(new MirroredRows(
                StoringConnectorPublisher.CopyIdOf, new HashSet<Guid> { StoringConnectorPublisher.CopyIdOf(FakeRemote.Pump) })));
            device.Setup(p => p.PublishDeviceEventsAsync(It.IsAny<IEnumerable<DeviceEvent>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<DeviceEvent> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.Device).Returns(device.Object);
            publisher.Setup(p => p.Copied).Returns(this);
            publisher.Setup(p => p.State).Returns(_state);

            var service = new NocturneRemoteConnectorService(
                new HttpClient(Remote),
                Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
                NullLogger<NocturneRemoteConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                _lookups,
                Mock.Of<ITenantAccessor>(),
                Time,
                publisher.Object);
            var config = new NocturneRemoteConnectorConfiguration { Url = "https://remote.example", AccessToken = "token", MaxCount = PageSize };
            foreach (var property in config.GetType().GetProperties())
            {
                if (property.GetCustomAttribute<ConnectorPropertyAttribute>() is { } toggle
                    && ConnectorSyncToggles.ByPropertyKey.TryGetValue(toggle.Key, out var toggled))
                    property.SetValue(config, toggled == type || AlsoOn.Contains(toggled));
            }

            return service.SyncDataAsync(request ?? new SyncRequest(), config, CancellationToken.None);
        }
    }

    /// <summary>A remote with one collection, which lists and finds records as the V4 API does.</summary>
    private sealed class FakeRemote(string endpoint) : HttpMessageHandler
    {
        public static readonly Guid Pump = Guid.Parse("0199aaaa-0000-7000-8000-000000000002");

        public Dictionary<string, DateTime> Records { get; } = [];

        /// <summary>Records found by id and not listed.</summary>
        public HashSet<string> Hidden { get; } = [];

        public DateTime VisibleFrom { get; set; } = DateTime.MinValue;

        public Dictionary<string, double> Insulin { get; } = [];

        public HttpStatusCode? LookupStatus { get; set; }

        /// <summary>Whether the list fails.</summary>
        public bool Unavailable { get; set; }

        /// <summary>Other lists that fail.</summary>
        public HashSet<string> FailingLists { get; } = [];

        /// <summary>Other lists that fail below 20 days ago, and serve what is newer.</summary>
        public HashSet<string> FailingRanges { get; } = [];

        /// <summary>Has again every record the mirror holds.</summary>
        public void Restore(Mirror mirror)
        {
            foreach (var record in mirror.Stored.Values)
                Records[record.LegacyId] = record.At;
        }

        /// <summary>How many lookups are answered before every one finds nothing.</summary>
        public int LookupsAnswered { get; set; } = int.MaxValue;

        public Dictionary<string, HttpStatusCode> Failing { get; } = [];

        public List<string> Lookups { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath != endpoint && uri.AbsolutePath.StartsWith(endpoint + "/", StringComparison.Ordinal))
            {
                var id = uri.AbsolutePath[(endpoint.Length + 1)..];
                return Task.FromResult(new HttpResponseMessage(Lookup(id))
                {
                    Content = Json(JsonSerializer.Serialize(Wire(id, Records.GetValueOrDefault(id)))),
                });
            }

            if (uri.AbsolutePath == NocturneRemoteConstants.PatientInsulins)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("[]") });
            if (uri.AbsolutePath == NocturneRemoteConstants.PatientDevices)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""[{"id":"{{Pump}}"}]""") });

            if ((Unavailable && uri.AbsolutePath == endpoint) || FailingLists.Contains(uri.AbsolutePath))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var query = HttpUtility.ParseQueryString(uri.Query);
            var limit = int.Parse(query["limit"]!, CultureInfo.InvariantCulture);
            var offset = int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture);
            var from = Bound(query["from"]) ?? DateTime.MinValue;
            var to = Bound(query["to"]) ?? DateTime.MaxValue;
            if (FailingRanges.Contains(uri.AbsolutePath) && from < Now.AddDays(-20))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            var page = uri.AbsolutePath != endpoint
                ? []
                : Records.Where(r => r.Value >= VisibleFrom && r.Value >= from && r.Value <= to)
                    .Where(r => !Hidden.Contains(r.Key))
                    .OrderByDescending(r => r.Value).Skip(offset).Take(limit)
                    .Select(r => Wire(r.Key, r.Value)).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = Json(JsonSerializer.Serialize(new { data = page, pagination = new { limit, offset } })),
            });
        }

        /// <summary>A temp basal names its time by its start, every other record by its timestamp.</summary>
        private Dictionary<string, object> Wire(string id, DateTime at) => new()
        {
            ["id"] = id,
            ["timestamp"] = at,
            ["startTimestamp"] = at,
            ["insulin"] = Insulin.GetValueOrDefault(id),
            ["patientDeviceId"] = Pump,
        };

        private HttpStatusCode Lookup(string id)
        {
            Lookups.Add(id);
            if (Lookups.Count > LookupsAnswered)
                return HttpStatusCode.NotFound;
            if (Failing.TryGetValue(id, out var failure))
                return failure;

            return LookupStatus
                ?? ((Records.TryGetValue(id, out var at) && at >= VisibleFrom)
                    ? HttpStatusCode.OK
                    : HttpStatusCode.NotFound);
        }

        private static DateTime? Bound(string? value) =>
            value is null ? null : DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

        private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    }
}
