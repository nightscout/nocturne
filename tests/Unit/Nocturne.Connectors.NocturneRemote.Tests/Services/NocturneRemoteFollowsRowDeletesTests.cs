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
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>
/// The mirror follows the deletes of what is no V4 record: state spans, activities, sleep, steps, heart rate, device
/// statuses and foods.
/// </summary>
public class NocturneRemoteFollowsRowDeletesTests
{
    private const string Prefix = "nocturneremote_";
    private static readonly DateTime Now = new(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<SyncDataType, CopiedRowKind> Followed => new()
    {
        { SyncDataType.StateSpans, CopiedRowKind.StateSpan },
        { SyncDataType.Activity, CopiedRowKind.StateSpan },
        { SyncDataType.Sleep, CopiedRowKind.SleepSession },
        { SyncDataType.Activity, CopiedRowKind.SleepSession },
        { SyncDataType.HeartRate, CopiedRowKind.HeartRate },
        { SyncDataType.Activity, CopiedRowKind.HeartRate },
        { SyncDataType.Activity, CopiedRowKind.StepCount },
        { SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus },
        { SyncDataType.Food, CopiedRowKind.Food },
    };

    [Theory]
    [MemberData(nameof(Followed))]
    public async Task ARowDeletedOnTheRemote_GoesFromTheMirror(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.Both(Now.AddDays(-20));
        var older = mirror.OnlyHere(Now.AddDays(-9));
        var recent = mirror.OnlyHere(Now.AddHours(-5));
        mirror.Both(Now.AddHours(-1));

        (await mirror.SyncAsync(type)).Errors.Should().BeEmpty();

        mirror.Deleted.Should().BeEquivalentTo([older, recent]);
    }

    [Theory]
    [MemberData(nameof(Followed))]
    public async Task ARowTheRemoteFindsButDoesNotList_Stays(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.Both(Now.AddHours(-9));
        mirror.Remote.Hidden.Add(mirror.Both(Now.AddHours(-5)));

        await mirror.SyncAsync(type);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A token limited to 24 hours, or another instance at the address, lists none of the older rows.</summary>
    [Theory]
    [MemberData(nameof(Followed))]
    public async Task ARow_WithNoOlderOneThatBothHold_Stays(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        var row = mirror.OnlyHere(Now.AddHours(-9));
        if (kind != CopiedRowKind.Food)
            mirror.Both(Now.AddHours(-1));

        await mirror.SyncAsync(type);

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().NotContain(row);
    }

    /// <summary>The older row that proves the delete can be before the time a comparison covers.</summary>
    [Fact]
    public async Task AnOlderRowOutsideTheWindow_ProvesTheDelete()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-90));
        var deleted = mirror.OnlyHere(Now.AddDays(-2));

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>A token can have the right to some categories only, and lists none of the others.</summary>
    [Fact]
    public async Task ASpan_IsNotProvedDeletedByAnotherCategory()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2), StateSpanCategory.Exercise);
        mirror.OnlyHere(Now.AddHours(-5), StateSpanCategory.PumpMode);

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task WithOnlyActivityOn_OverridesAreLeftAlone()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2), StateSpanCategory.Override);
        mirror.OnlyHere(Now.AddHours(-5), StateSpanCategory.Override);

        await mirror.SyncAsync(SyncDataType.Activity);

        mirror.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task ASpanAPersonEditedHere_AndOneThisInstanceOpenedItself_Stay()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.OnlyHere(Now.AddHours(-5), edited: true);
        mirror.OnlyHere(Now.AddHours(-4), key: "status-override-1");

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task ASpanWithAnEndHere_AndNoneThere_IsNotAMissingOne()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-5));
        mirror.Remote.OpenSpans = true;

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().BeEmpty();
    }

    /// <summary>A reading stored again there under a new id keeps the row, and the id, that its sync identifier names here.</summary>
    [Fact]
    public async Task AHeartRateListedUnderItsSyncIdentifier_Stays()
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.Both(Now.AddDays(-2));
        mirror.OnlyHere(Now.AddHours(-5), syncIdentifier: "watch:1@xdrip");
        mirror.Remote.Sync[mirror.OnlyThere(Now.AddHours(-5), source: "xdrip")] = "watch:1";
        var newest = mirror.Both(Now.AddMinutes(-1));

        await mirror.SyncAsync(SyncDataType.HeartRate);

        mirror.Deleted.Should().BeEmpty();
        mirror.Published.OfType<HeartRate>().Should().OnlyContain(r => r.Id == newest);
    }

    /// <summary>All copies are stored under one data source, so two sources with one identifier need one each.</summary>
    [Fact]
    public async Task TwoSourcesWithOneSyncIdentifier_KeepOneEach()
    {
        var mirror = new Mirror(CopiedRowKind.StepCount);
        mirror.Remote.Sync[mirror.OnlyThere(Now.AddHours(-3), source: "oura-connector")] = "steps-total:1";
        var copy = mirror.OnlyThere(Now.AddHours(-3), source: "nocturne-remote-connector");
        (mirror.Remote.Sync[copy], mirror.Remote.Origins[copy]) = ("steps-total:1", "oura-connector");

        await mirror.SyncAsync(SyncDataType.Activity);

        mirror.Published.OfType<StepCount>().Select(r => r.SyncIdentifier).Should().BeEquivalentTo(
            ["steps-total:1@oura-connector", "steps-total:1@nocturne-remote-connector/oura-connector"]);
    }

    /// <summary>One source sends all the time and moves the point where the crawl resumes. Another sends its morning at noon.</summary>
    [Fact]
    public async Task ASourceThatSendsLate_IsCopiedByTheComparison_Once()
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.Both(Now.AddHours(-9));
        mirror.Both(Now.AddMinutes(-1));
        var late = mirror.OnlyThere(Now.AddHours(-5), source: "google-health-connector");

        await mirror.SyncAsync(SyncDataType.HeartRate);
        mirror.Published.OfType<HeartRate>().Where(r => r.Id == late).Should().ContainSingle()
            .Which.OriginSource.Should().Be("google-health-connector");

        mirror.Published.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.HeartRate);
        mirror.Published.OfType<HeartRate>().Should().NotContain(r => r.Id == late);
    }

    /// <summary>A held delete of one source keeps no other source's late records away, also with the doses held.</summary>
    [Theory]
    [InlineData(CopiedRowKind.HeartRate)]
    [InlineData(CopiedRowKind.StateSpan)]
    public async Task WhileDeletesAreHeld_ALateSourceIsCopied(CopiedRowKind held)
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.Both(Now.AddDays(-2));
        mirror.AlsoBoth(CopiedRowKind.StateSpan, Now.AddDays(-20));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            mirror.AlsoOnlyHere(held, Now.AddMinutes(-10 * i), "watch");
        var late = mirror.OnlyThere(Now.AddMinutes(-300), source: "google-health-connector");
        var again = mirror.OnlyThere(Now.AddMinutes(-310), source: "watch");

        var result = await mirror.SyncAsync(SyncDataType.StateSpans, SyncDataType.HeartRate);

        result.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        mirror.Deleted.Should().BeEmpty();
        var published = mirror.Published.OfType<HeartRate>().Select(r => r.Id).ToList();
        published.Should().Contain(late);
        published.Contains(again).Should().Be(held != CopiedRowKind.HeartRate, "it can be a row that stays, under a new id");
    }

    /// <summary>
    /// A crawl resumes from the newest row the mirror has, so one the remote got later with an older time is stored by the
    /// comparison, under the key the crawl gives it.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.StateSpan)]
    [InlineData(SyncDataType.Activity, CopiedRowKind.StateSpan)]
    [InlineData(SyncDataType.Sleep, CopiedRowKind.SleepSession)]
    [InlineData(SyncDataType.Activity, CopiedRowKind.SleepSession)]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.ProfileActivation)]
    [InlineData(SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus)]
    public async Task ARowThatArrivesLate_IsCopiedByTheComparison_Once(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.Both(Now.AddDays(-90));
        mirror.Both(Now.AddHours(-8));
        mirror.Both(Now.AddHours(-1));
        var today = mirror.OnlyThere(Now.AddHours(-9));
        var weeksAgo = mirror.OnlyThere(Now.AddDays(-20));
        mirror.OnlyThere(Now.AddDays(-40));

        await mirror.SyncAsync(type);

        mirror.CopiedIds(kind).Should().BeEquivalentTo([today, weeksAgo]);
        if (kind == CopiedRowKind.SleepSession)
            mirror.Published.OfType<SleepSession>().Should().OnlyContain(night => night.Stages != null && night.Stages.Count == 1);

        mirror.Published.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(type);
        mirror.CopiedIds(kind).Should().BeEmpty();
    }

    /// <summary>
    /// A person deleted one row here and moved another out of the time compared. Neither is stored again.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.StateSpan)]
    [InlineData(SyncDataType.Sleep, CopiedRowKind.SleepSession)]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.ProfileActivation)]
    [InlineData(SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus)]
    public async Task ARowAPersonDeletedOrMovedHere_StaysAsTheyLeftIt(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var deleted = mirror.OnlyThere(Now.AddHours(-9));
        mirror.DeletedByPerson.Add(deleted);
        mirror.Move(mirror.Both(Now.AddHours(-8)), Now.AddDays(-60));

        await mirror.SyncAsync(type);

        mirror.CopiedIds(kind).Should().BeEquivalentTo(
            kind == CopiedRowKind.StateSpan ? Array.Empty<string>() : [deleted], "the store itself refuses the others");
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>
    /// The remote shows another source's copy of a span that a person deleted or edited here, seconds from it. While the
    /// remote finds the span by its id, the copy stands for it. One of another state, or minutes away, is another span.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACopyOfASpanAPersonChangedHere_IsNotStored(bool deletedHere)
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var changed = deletedHere ? mirror.OnlyThere(Now.AddHours(-9)) : mirror.Both(Now.AddHours(-9));
        mirror.Remote.Hidden.Add(changed);
        if (deletedHere)
            mirror.DeleteAsPerson(changed, Now.AddHours(-9));
        else
            mirror.Move(changed, Now.AddHours(-7));
        mirror.OnlyThere(Now.AddHours(-9).AddSeconds(5));
        var minutesAway = mirror.OnlyThere(Now.AddHours(-9).AddMinutes(4));
        var ofAnotherState = mirror.OnlyThere(Now.AddHours(-9).AddSeconds(2));
        mirror.Remote.States[ofAnotherState] = "Paused";

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().BeEquivalentTo([minutesAway, ofAnotherState]);
    }

    /// <summary>The remote shows no copy of the changed span: one near it has another state, and one of its state is minutes away.</summary>
    [Fact]
    public async Task ASpanMinutesFromAChangedOne_IsNoCopyOfIt()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var changed = mirror.OnlyThere(Now.AddHours(-9));
        mirror.Remote.Hidden.Add(changed);
        mirror.DeleteAsPerson(changed, Now.AddHours(-9));
        var ofAnotherState = mirror.OnlyThere(Now.AddHours(-9).AddSeconds(2));
        mirror.Remote.States[ofAnotherState] = "Paused";
        var minutesAway = mirror.OnlyThere(Now.AddHours(-9).AddMinutes(4));

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().BeEquivalentTo([minutesAway, ofAnotherState]);
    }

    /// <summary>The mirror has the copy that stands for the changed span, so a further span near them is one of its own.</summary>
    [Fact]
    public async Task ASpanNearAHeldCopyOfAChangedOne_IsStored()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var changed = mirror.OnlyThere(Now.AddHours(-9));
        mirror.Remote.Hidden.Add(changed);
        mirror.DeleteAsPerson(changed, Now.AddHours(-9));
        mirror.Both(Now.AddHours(-9).AddSeconds(5));
        var next = mirror.OnlyThere(Now.AddHours(-9).AddSeconds(25));

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().Equal(next);
    }

    [Fact]
    public async Task ACopyOfAChangedSpanTheRemoteDoesNotAnswerFor_WaitsForTheNextComparison()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var changed = Guid.CreateVersion7().ToString();
        mirror.DeleteAsPerson(changed, Now.AddHours(-9));
        mirror.Remote.Failing.Add(changed);
        var near = mirror.OnlyThere(Now.AddHours(-9).AddSeconds(5));
        var elsewhere = mirror.OnlyThere(Now.AddHours(-5));

        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().Equal(elsewhere);

        mirror.Published.Clear();
        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().Equal(near);
    }

    /// <summary>A list of nights shows every one, so only a night of the same start is the deleted one under a new id.</summary>
    [Fact]
    public async Task ANightStoredAgainUnderANewId_IsNotStored_AndOneSecondsAwayIs()
    {
        var mirror = new Mirror(CopiedRowKind.SleepSession);
        mirror.Both(Now.AddDays(-9));
        mirror.Both(Now.AddHours(-1));
        mirror.DeleteAsPerson(Guid.CreateVersion7().ToString(), Now.AddHours(-30));
        mirror.OnlyThere(Now.AddHours(-30));
        var other = mirror.OnlyThere(Now.AddHours(-30).AddSeconds(5));

        await mirror.SyncAsync(SyncDataType.Sleep);

        mirror.CopiedIds(CopiedRowKind.SleepSession).Should().Equal(other);
    }

    /// <summary>A row the remote stored again under a new id has the time of the old one. One near it is another row.</summary>
    [Fact]
    public async Task ASpanTheRemoteStoredAgain_IsNotStoredBesideOneAPersonDeletedHere()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        mirror.DeleteAsPerson(Guid.CreateVersion7().ToString(), Now.AddHours(-9));
        mirror.DeleteAsPerson(Guid.CreateVersion7().ToString(), Now.AddHours(-5));
        mirror.DeleteAsPerson("", Now.AddHours(-5), key: "status-override-1");
        mirror.OnlyThere(Now.AddHours(-9));
        var near = mirror.OnlyThere(Now.AddHours(-5).AddSeconds(3));
        var otherCategory = mirror.OnlyThere(Now.AddHours(-5), StateSpanCategory.PumpMode);

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().BeEquivalentTo([near, otherCategory]);
    }

    /// <summary>The address can name another instance now, which shares no older row with the mirror.</summary>
    [Theory]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.StateSpan)]
    [InlineData(SyncDataType.Sleep, CopiedRowKind.SleepSession)]
    [InlineData(SyncDataType.StateSpans, CopiedRowKind.ProfileActivation)]
    [InlineData(SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus)]
    public async Task ALateRow_WithNoOlderOneThatBothHold_IsNotCopied(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.OnlyThere(Now.AddDays(-20));
        mirror.Both(Now.AddHours(-9));
        var above = mirror.OnlyThere(Now.AddHours(-5));
        mirror.Both(Now.AddHours(-1));

        await mirror.SyncAsync(type);

        mirror.CopiedIds(kind).Should().Equal(above);
    }

    /// <summary>The remote shows a switch only while it was in force, and cannot be asked for one, so none is proved deleted.</summary>
    [Fact]
    public async Task ASwitchTheRemoteNoLongerShows_Stays()
    {
        var mirror = new Mirror(CopiedRowKind.ProfileActivation);
        mirror.Both(Now.AddDays(-20));
        mirror.Both(Now.AddHours(-12));
        mirror.OnlyHere(Now.AddHours(-9));
        mirror.Both(Now.AddHours(-1));

        (await mirror.SyncAsync(SyncDataType.StateSpans)).Errors.Should().BeEmpty();

        mirror.Deleted.Should().BeEmpty();
        mirror.Rows.Should().Be(4);
    }

    /// <summary>A temporary switch leaves the one under it running, which can have started long before the time compared.</summary>
    [Fact]
    public async Task ALateTemporarySwitch_OverOneFromMonthsAgo_IsCopied()
    {
        var mirror = new Mirror(CopiedRowKind.ProfileActivation);
        mirror.Remote.Lasting[mirror.Both(Now.AddDays(-60))] = null;
        mirror.Both(Now.AddHours(-1));
        var late = mirror.OnlyThere(Now.AddHours(-20));
        mirror.Remote.Lasting[late] = 2;

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.ProfileActivation).Should().Equal(late);
    }

    /// <summary>The remote recorded the switch again under a new id. The person here deleted it, so it stays deleted.</summary>
    [Fact]
    public async Task ASwitchStoredAgainUnderANewId_IsNotStoredBesideOneAPersonDeletedHere()
    {
        var mirror = new Mirror(CopiedRowKind.ProfileActivation);
        mirror.Both(Now.AddDays(-9));
        mirror.Both(Now.AddHours(-1));
        mirror.DeleteAsPerson(Guid.CreateVersion7().ToString(), Now.AddHours(-30));
        mirror.OnlyThere(Now.AddHours(-30));
        var next = mirror.OnlyThere(Now.AddHours(-20));
        mirror.Both(Now.AddHours(-10));

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.CopiedIds(CopiedRowKind.ProfileActivation).Should().Equal(next);
    }

    [Fact]
    public async Task ALateDeviceStatus_IsLiveOnlyForADay()
    {
        var mirror = new Mirror(CopiedRowKind.DeviceStatus);
        mirror.Both(Now.AddDays(-20));
        var yesterday = mirror.OnlyThere(Now.AddHours(-30));
        var today = mirror.OnlyThere(Now.AddHours(-9));
        mirror.Both(Now.AddHours(-1));

        await mirror.SyncAsync(SyncDataType.DeviceStatus);

        mirror.LateStatuses.Should().BeEquivalentTo([(yesterday, WriteOrigin.Backfill), (today, WriteOrigin.Live)]);
    }

    [Fact]
    public async Task WithOnlyActivityOn_ALateOverrideIsNotCopied_AndNoProfileIsWithSpansOn()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        mirror.OnlyThere(Now.AddHours(-9), StateSpanCategory.Override);
        await mirror.SyncAsync(SyncDataType.Activity);
        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().BeEmpty();

        var spans = new Mirror(CopiedRowKind.StateSpan);
        spans.Both(Now.AddDays(-2));
        spans.Both(Now.AddHours(-1));
        spans.OnlyThere(Now.AddHours(-9), StateSpanCategory.Profile);
        await spans.SyncAsync(SyncDataType.StateSpans);
        spans.CopiedIds(CopiedRowKind.StateSpan).Should().BeEmpty();
    }

    /// <summary>What may be a stored span under a new id waits until the remote says what became of the stored one.</summary>
    [Fact]
    public async Task ASpanAtTheTimeOfOneTheRemoteDidNotAnswerFor_Waits_AndOneOfAnotherCategoryDoesNot()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-2));
        mirror.Both(Now.AddHours(-1));
        var stored = mirror.OnlyHere(Now.AddHours(-9));
        mirror.Remote.Failing.Add(stored);
        var renamed = mirror.OnlyThere(Now.AddHours(-9));
        var other = mirror.OnlyThere(Now.AddHours(-9), StateSpanCategory.PumpMode);

        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().Equal(other);

        mirror.Published.Clear();
        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.Deleted.Should().Equal(stored);
        mirror.CopiedIds(CopiedRowKind.StateSpan).Should().Equal(renamed);
    }

    [Fact]
    public async Task ANightTheRemoteFailsToGive_HoldsNoOther_AndIsAskedForAgain()
    {
        var mirror = new Mirror(CopiedRowKind.SleepSession);
        mirror.Both(Now.AddDays(-9));
        mirror.Both(Now.AddHours(-1));
        var failing = mirror.OnlyThere(Now.AddHours(-30));
        var next = mirror.OnlyThere(Now.AddHours(-54));
        mirror.Remote.Failing.Add(failing);

        await mirror.SyncAsync(SyncDataType.Sleep);
        mirror.CopiedIds(CopiedRowKind.SleepSession).Should().Equal(next);

        mirror.Published.Clear();
        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.Sleep);
        mirror.CopiedIds(CopiedRowKind.SleepSession).Should().Equal(failing);
    }

    [Fact]
    public async Task WithHeartRateOff_TheActivityCopiesEverySourceOfIt_WithItsOrigin()
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.OnlyThere(Now.AddHours(-3), source: "google-health-connector");
        mirror.OnlyThere(Now.AddHours(-2), source: "xdrip");

        await mirror.SyncAsync(SyncDataType.Activity);

        mirror.Published.OfType<HeartRate>().Select(r => r.OriginSource).Should().BeEquivalentTo(["google-health-connector", "xdrip"]);
    }

    /// <summary>
    /// A token limited to 24 hours sees a span while its end is in them, and an open one always. So an open span, or one
    /// that ended late, does not show that a span which started after it is deleted.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(80)]
    public async Task ASpanThatWasNotOverYet_DoesNotProveTheDeleteOfAnotherOne(int? hours)
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Remote.Lasting[mirror.Both(Now.AddHours(-90))] = hours;
        mirror.Remote.Hidden.Add(mirror.Both(Now.AddHours(-60)));
        mirror.Remote.HiddenAreNotFound = true;

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A remote that lists one source a day lists nothing of the others, though it has them.</summary>
    [Theory]
    [InlineData(SyncDataType.HeartRate, CopiedRowKind.HeartRate)]
    [InlineData(SyncDataType.Activity, CopiedRowKind.StepCount)]
    public async Task ARemoteThatCannotListEverySource_ComparesNoSeries(SyncDataType type, CopiedRowKind kind)
    {
        var mirror = new Mirror(kind);
        mirror.Remote.ListsEverySource = false;
        mirror.Both(Now.AddDays(-2));
        mirror.OnlyHere(Now.AddHours(-5));

        (await mirror.SyncAsync(type)).Errors.Should().BeEmpty();

        mirror.Deleted.Should().BeEmpty();
        mirror.Remote.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task MoreMissingThanTheLimit_DeletesNone_AndSaysSo()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-20));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            mirror.OnlyHere(Now.AddHours(-5 - i));

        var result = await mirror.SyncAsync(SyncDataType.StateSpans);

        result.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>The delete of one source of heart rate passes the limit. A deleted override follows all the same.</summary>
    [Fact]
    public async Task AHeldSeries_DoesNotHoldWhatAPersonEnters_ButTheOtherWayRoundItDoes()
    {
        var spans = new Mirror(CopiedRowKind.StateSpan);
        spans.Both(Now.AddDays(-20));
        var deleted = spans.OnlyHere(Now.AddHours(-5));
        spans.AlsoBoth(CopiedRowKind.HeartRate, Now.AddDays(-20));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            spans.AlsoOnlyHere(CopiedRowKind.HeartRate, Now.AddMinutes(-i));

        var result = await spans.SyncAsync(SyncDataType.StateSpans, SyncDataType.HeartRate);

        result.Reason.Should().Be(ConnectorSyncReason.RemoteDeletesHeld);
        spans.Deleted.Should().Equal(deleted);

        var held = new Mirror(CopiedRowKind.StateSpan);
        held.Both(Now.AddDays(-20));
        for (var i = 0; i <= NocturneRemoteConnectorService.MaxDeletes; i++)
            held.OnlyHere(Now.AddHours(-i));
        held.AlsoBoth(CopiedRowKind.HeartRate, Now.AddDays(-20));
        held.AlsoOnlyHere(CopiedRowKind.HeartRate, Now.AddMinutes(-5));

        await held.SyncAsync(SyncDataType.StateSpans, SyncDataType.HeartRate);

        held.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task ALookupThatFails_KeepsTheRow_AndTheNextComparisonAsksAgain()
    {
        var mirror = new Mirror(CopiedRowKind.SleepSession);
        mirror.Both(Now.AddDays(-20));
        var deleted = mirror.OnlyHere(Now.AddHours(-5));
        mirror.Remote.Failing.Add(deleted);

        await mirror.SyncAsync(SyncDataType.Sleep);
        mirror.Deleted.Should().BeEmpty();

        mirror.Remote.Failing.Clear();
        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.Sleep);
        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>A remote that is starting can answer for a while that nothing exists.</summary>
    [Fact]
    public async Task ARemoteThatFindsNothingById_DeletesNothing()
    {
        var mirror = new Mirror(CopiedRowKind.SleepSession);
        mirror.Both(Now.AddDays(-20));
        mirror.OnlyHere(Now.AddHours(-5));
        mirror.Remote.FindsNothing = true;

        await mirror.SyncAsync(SyncDataType.Sleep);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>It can also stop finding what it has while the rows are asked for.</summary>
    [Fact]
    public async Task ARemoteThatStopsFindingById_DeletesNothing()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-20));
        mirror.OnlyHere(Now.AddHours(-5));
        mirror.Remote.FindsNothingAfter = 1;

        await mirror.SyncAsync(SyncDataType.StateSpans);

        mirror.Remote.Lookups.Should().HaveCount(3);
        mirror.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task ARowFoundButNotListed_IsAskedForAgainOnlyHoursLater()
    {
        var mirror = new Mirror(CopiedRowKind.StateSpan);
        mirror.Both(Now.AddDays(-20));
        mirror.Remote.Hidden.Add(mirror.Both(Now.AddHours(-5)));
        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.Remote.Lookups.Clear();

        mirror.Time.Advance(TimeSpan.FromHours(1));
        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.Remote.Lookups.Should().BeEmpty();

        mirror.Time.Advance(TimeSpan.FromHours(6));
        await mirror.SyncAsync(SyncDataType.StateSpans);
        mirror.Remote.Lookups.Should().NotBeEmpty();
    }

    /// <summary>A food has no time there, so one that was copied later proves the delete too.</summary>
    [Fact]
    public async Task AFoodCopiedBeforeEveryOtherOne_IsFollowed()
    {
        var mirror = new Mirror(CopiedRowKind.Food);
        var deleted = mirror.OnlyHere(Now.AddDays(-20));
        mirror.Both(Now.AddDays(-1));

        await mirror.SyncAsync(SyncDataType.Food);

        mirror.Deleted.Should().Equal(deleted);
    }

    /// <summary>The remote finds a night by its uuid alone, so a night under another id would look deleted.</summary>
    [Fact]
    public async Task ANightUnderAnIdThatIsNoUuid_Stays()
    {
        var mirror = new Mirror(CopiedRowKind.SleepSession);
        mirror.Both(Now.AddDays(-20));
        mirror.OnlyHere(Now.AddHours(-5), key: "65f0000000000000000000d1");

        await mirror.SyncAsync(SyncDataType.Sleep);

        mirror.Deleted.Should().BeEmpty();
    }

    /// <summary>A list of foods is asked for a page at a time, so a food past the first page is not taken for deleted.</summary>
    [Fact]
    public async Task FoodsPastTheFirstPage_AreCopied_AndStay()
    {
        var mirror = new Mirror(CopiedRowKind.Food);
        for (var i = 0; i < 120; i++)
            mirror.Both(Now.AddDays(-1));

        await mirror.SyncAsync(SyncDataType.Food);

        mirror.PublishedFoods.Should().Be(120);
        mirror.Remote.Lookups.Should().BeEmpty();
    }

    [Fact]
    public async Task HeartRatesAndSteps_AreCopiedWithTheSourceTheyHaveThere()
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.OnlyThere(Now.AddHours(-3), source: "google-health-connector");
        mirror.OnlyThere(Now.AddHours(-2), source: "glooko-connector");
        mirror.Remote.Origins[mirror.OnlyThere(Now.AddHours(-1), source: "nocturne-remote-connector")] = "oura-connector";

        await mirror.SyncAsync(SyncDataType.HeartRate);
        mirror.Published.OfType<HeartRate>().Select(r => (r.DataSource, r.OriginSource)).Should().BeEquivalentTo(
        [
            ("nocturne-remote-connector", "google-health-connector"),
            ("nocturne-remote-connector", "glooko-connector"),
            ("nocturne-remote-connector", "nocturne-remote-connector/oura-connector"),
        ]);

        var steps = new Mirror(CopiedRowKind.StepCount);
        steps.OnlyThere(Now.AddHours(-3), source: "glooko-connector");
        var result = await steps.SyncAsync(SyncDataType.Activity);
        steps.Published.OfType<StepCount>().Should().ContainSingle().Which.OriginSource.Should().Be("glooko-connector");
        result.ItemsSynced[SyncDataType.Activity].Should().Be(1);
    }

    /// <summary>
    /// A mirror from before the origins resumes heart rate from its newest one. The first run that finds the list of
    /// every source reads all of it, so the stored ones get their origin, and the next reads on from there.
    /// </summary>
    [Fact]
    public async Task TheFirstRunThatFindsEverySource_ReadsTheWholeHistory()
    {
        var mirror = new Mirror(CopiedRowKind.HeartRate);
        mirror.OnlyThere(Now.AddDays(-200));
        mirror.OnlyThere(Now.AddHours(-1));
        mirror.Remote.ListsEverySource = false;
        await mirror.SyncAsync(SyncDataType.HeartRate);

        mirror.Remote.ListsEverySource = true;
        mirror.Published.Clear();
        await mirror.SyncAsync(SyncDataType.HeartRate);
        mirror.Published.Should().HaveCount(2);

        mirror.Published.Clear();
        await mirror.SyncAsync(SyncDataType.HeartRate);
        mirror.Published.Should().HaveCount(1);
    }

    [Fact]
    public async Task ATokenWithoutTheRightToReadSteps_CopiesTheOtherActivity_AndNamesThem()
    {
        var mirror = new Mirror(CopiedRowKind.StepCount);
        mirror.OnlyThere(Now.AddHours(-3));
        mirror.Remote.RefusesSteps = true;

        var result = await mirror.SyncAsync(SyncDataType.Activity);

        result.Success.Should().BeTrue();
        result.TypesNotPermitted.Should().Equal(SyncDataType.Steps);
        mirror.Remote.Requests.Should().Contain(url => url.Contains(NocturneRemoteConstants.Activity, StringComparison.Ordinal));
    }

    private sealed class Mirror(CopiedRowKind held)
    {
        private readonly List<(CopiedRowKind Kind, CopiedRow Row)> _stored = [];
        private readonly InMemoryConnectorStateStore _state = new();
        private readonly RecordLookups _lookups = new();

        public FakeRemote Remote { get; } = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(Now));

        public List<string> Deleted { get; } = [];

        public List<object> Published { get; } = [];

        /// <summary>The ids of the rows a person deleted here.</summary>
        public HashSet<string> DeletedByPerson { get; } = [];

        /// <summary>The device statuses the comparison published, with the origin of each.</summary>
        public List<(string Id, WriteOrigin Origin)> LateStatuses { get; } = [];

        public int Rows => _stored.Count;

        /// <summary>The remote's ids of the published rows of <paramref name="kind"/> that were not stored before.</summary>
        public IEnumerable<string> CopiedIds(CopiedRowKind kind) =>
            Published.Select(record => record switch
                {
                    StateSpan span when kind == CopiedRowKind.StateSpan => span.OriginalId![Prefix.Length..],
                    Activity activity when kind == CopiedRowKind.StateSpan => activity.Id![Prefix.Length..],
                    SleepSession night when kind == CopiedRowKind.SleepSession => night.OriginalId!,
                    ProfileActivation activation when kind == CopiedRowKind.ProfileActivation => activation.SyncIdentifier!,
                    DeviceStatus status when kind == CopiedRowKind.DeviceStatus => status.Id!,
                    _ => null,
                })
                .OfType<string>().Where(id => !_heldBefore.Contains(id));

        private readonly HashSet<string> _heldBefore = [];

        /// <summary>The rows a person edited or deleted here, with the time they were copied with.</summary>
        private readonly List<CopiedRow> _changedByPerson = [];

        public void DeleteAsPerson(string id, DateTime at, string? key = null)
        {
            DeletedByPerson.Add(id);
            var row = Row(held, id, at, StateSpanCategory.Exercise);
            _changedByPerson.Add(key is null ? row : row with { Key = key });
        }

        /// <summary>A person gives the stored row of <paramref name="id"/> another time.</summary>
        public void Move(string id, DateTime at)
        {
            var index = _stored.FindIndex(row => row.Row.Key.EndsWith(id, StringComparison.Ordinal));
            _changedByPerson.Add(_stored[index].Row);
            _stored[index] = (_stored[index].Kind, _stored[index].Row with { At = at, EditedByPerson = true });
        }

        public int PublishedFoods { get; private set; }

        public string Both(DateTime at, StateSpanCategory category = StateSpanCategory.Exercise)
        {
            var id = OnlyThere(at, category);
            _stored.Add((held, Row(held, id, at, category)));
            _heldBefore.Add(id);
            return id;
        }

        public string OnlyThere(DateTime at, StateSpanCategory category = StateSpanCategory.Exercise, string? source = null) =>
            Remote.Add(held, at, category, source);

        public string OnlyHere(
            DateTime at, StateSpanCategory category = StateSpanCategory.Exercise, bool edited = false, string? key = null,
            string? syncIdentifier = null)
        {
            var id = Guid.CreateVersion7().ToString();
            var row = Row(held, id, at, category) with { EditedByPerson = edited, SyncIdentifier = syncIdentifier };
            _stored.Add((held, key is null ? row : row with { Key = key }));
            return id;
        }

        public void AlsoBoth(CopiedRowKind kind, DateTime at) =>
            _stored.Add((kind, Row(kind, Remote.Add(kind, at, default, null), at, default)));

        public void AlsoOnlyHere(CopiedRowKind kind, DateTime at, string? origin = null) =>
            _stored.Add((kind, Row(kind, Guid.CreateVersion7().ToString(), at, default) with { OriginSource = origin }));

        private static CopiedRow Row(CopiedRowKind kind, string id, DateTime at, StateSpanCategory category) =>
            new(Guid.CreateVersion7(), kind == CopiedRowKind.StateSpan ? Prefix + id : id, at, EditedByPerson: false,
                Category: kind == CopiedRowKind.StateSpan ? category : null);

        private Task<bool> StoreAsync<T>(IEnumerable<T> records) where T : class
        {
            foreach (var record in records)
            {
                Published.Add(record);
                var (kind, id, at, sync) = record switch
                {
                    HeartRate h => (CopiedRowKind.HeartRate, h.Id!, h.Timestamp, h.SyncIdentifier),
                    StepCount c => (CopiedRowKind.StepCount, c.Id!, c.Timestamp, c.SyncIdentifier),
                    StateSpan s => (CopiedRowKind.StateSpan, s.OriginalId!, s.StartTimestamp, null),
                    SleepSession s => (CopiedRowKind.SleepSession, s.OriginalId!, s.StartTime, null),
                    ProfileActivation a => (CopiedRowKind.ProfileActivation, a.SyncIdentifier!, a.StartTimestamp, null),
                    DeviceStatus s => (CopiedRowKind.DeviceStatus, s.Id!, DateTime.Parse(s.CreatedAt!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal), null),
                    _ => throw new NotSupportedException(),
                };
                if (DeletedByPerson.Contains(id))
                    continue;
                if (!_stored.Exists(row => row.Row.Key == id || (sync is not null && row.Row.SyncIdentifier == sync)))
                    _stored.Add((kind, Row(kind, id, at, default) with
                    {
                        Key = id,
                        SyncIdentifier = sync,
                        Category = (record as StateSpan)?.Category,
                    }));
            }

            return Task.FromResult(true);
        }

        public Task<SyncResult> SyncAsync(params SyncDataType[] types)
        {
            var newest = _stored.Count == 0 ? Now.AddDays(-1) : _stored.Max(row => row.Row.At);
            var copied = new Mock<ICopiedRecords>();
            copied.Setup(c => c.GetRowsAsync(It.IsAny<CopiedRowKind>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CopiedRowKind kind, string _, DateTime from, DateTime to, CancellationToken _) =>
                    [.. _stored.Where(row => row.Kind == kind && (kind == CopiedRowKind.Food || (row.Row.At >= from && row.Row.At <= to))).Select(row => row.Row)]);
            copied.Setup(c => c.GetRowsChangedByPersonAsync(It.IsAny<CopiedRowKind>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CopiedRowKind _, string _, DateTime from, DateTime to, CancellationToken _) =>
                    [.. _changedByPerson.Where(row => row.At >= from && row.At <= to)]);
            copied.Setup(c => c.GetHeldRowsAsync(It.IsAny<CopiedRowKind>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CopiedRowKind kind, string _, IReadOnlyCollection<string> keys, CancellationToken _) =>
                    _stored.Where(row => row.Kind == kind && keys.Contains(row.Row.Key)).Select(row => row.Row.Key).ToHashSet());
            copied.Setup(c => c.DeleteRowsAsync(It.IsAny<CopiedRowKind>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((CopiedRowKind kind, string _, IReadOnlyCollection<string> keys, CancellationToken _) =>
                {
                    Deleted.AddRange(keys.Select(key => kind == CopiedRowKind.StateSpan ? key[Prefix.Length..] : key));
                    return _stored.RemoveAll(row => row.Kind == kind && keys.Contains(row.Row.Key));
                });

            var metadata = new Mock<IMetadataPublisher>();
            metadata.SetReturnsDefault(Task.FromResult(true));
            metadata.Setup(p => p.GetLatestActivityTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            metadata.Setup(p => p.GetLatestStateSpanTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);
            metadata.Setup(p => p.GetStateSpansKeyedAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            metadata.Setup(p => p.GetTakenStateSpanKeysAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) => keys
                    .Where(key => DeletedByPerson.Contains(key[Prefix.Length..]) || _stored.Exists(row => row.Row.Key == key)).ToHashSet());
            metadata.Setup(p => p.PublishStateSpansAsync(It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<StateSpan> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            metadata.Setup(p => p.PublishProfileActivationsAsync(It.IsAny<IEnumerable<ProfileActivation>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<ProfileActivation> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            metadata.Setup(p => p.PublishSleepSessionsAsync(It.IsAny<IEnumerable<SleepSession>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<SleepSession> records, string _, CancellationToken _) => StoreAsync(records));
            metadata.Setup(p => p.PublishHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<HeartRate> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            metadata.Setup(p => p.PublishStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<StepCount> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            metadata.Setup(p => p.PublishFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback((IEnumerable<Food> foods, string _, WriteOrigin _, CancellationToken _) => PublishedFoods += foods.Count()).ReturnsAsync(true);
            var device = new Mock<IDevicePublisher>();
            device.SetReturnsDefault(Task.FromResult(true));
            device.SetReturnsDefault(Task.FromResult<MirroredRows?>(MirroredRows.None));
            device.Setup(p => p.PublishDeviceStatusAsync(It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<DeviceStatus> records, string _, WriteOrigin _, CancellationToken _) => StoreAsync(records));
            device.Setup(p => p.PublishRecentDeviceStatusAsync(It.IsAny<IEnumerable<DeviceStatus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Returns(async (IEnumerable<DeviceStatus> records, string _, WriteOrigin origin, CancellationToken _) =>
                {
                    var late = records.ToList();
                    LateStatuses.AddRange(late.Select(status => (status.Id!, origin)));
                    await StoreAsync(late);
                    return late.Count;
                });
            var treatments = new Mock<ITreatmentPublisher>();
            treatments.SetReturnsDefault(Task.FromResult<MirroredRows?>(MirroredRows.None));
            device.Setup(p => p.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(newest);

            // What the runs before this one have copied of the types that resume from their own crawl state.
            if (_stored.Count > 0 && _state.Resume.Count == 0)
                foreach (var collection in new[] { "Sleep", Remote.ListsEverySource ? "HeartRateOfEverySource" : "HeartRate", "StepsOfEverySource", "ProfileActivations" })
                    _state.Resume.TryAdd($"{collection}.Through", newest);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
            publisher.Setup(p => p.Treatments).Returns(treatments.Object);
            publisher.Setup(p => p.Metadata).Returns(metadata.Object);
            publisher.Setup(p => p.Device).Returns(device.Object);
            publisher.Setup(p => p.Copied).Returns(copied.Object);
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
            var config = new NocturneRemoteConnectorConfiguration
            {
                Url = "https://remote.example",
                AccessToken = "token",
                MaxCount = 50,
                MaxRetryAttempts = 1,
            };
            foreach (var property in config.GetType().GetProperties())
            {
                if (property.GetCustomAttribute<ConnectorPropertyAttribute>() is { } toggle
                    && ConnectorSyncToggles.ByPropertyKey.TryGetValue(toggle.Key, out var toggled))
                    property.SetValue(config, types.Contains(toggled));
            }

            return service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);
        }
    }

    /// <summary>A remote that lists and finds its rows as the API does.</summary>
    private sealed class FakeRemote : HttpMessageHandler
    {
        private sealed record Row(CopiedRowKind Kind, string Id, DateTime At, StateSpanCategory Category, string? Source);

        private readonly List<Row> _rows = [];

        /// <summary>Rows found by id and not listed.</summary>
        public HashSet<string> Hidden { get; } = [];

        /// <summary>Whether a hidden row is not found by id either, as with a token limited to 24 hours.</summary>
        public bool HiddenAreNotFound { get; set; }

        /// <summary>How many hours a span lasts, or null for an open one. The others last half an hour.</summary>
        public Dictionary<string, int?> Lasting { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public Dictionary<string, string> Sync { get; } = [];

        /// <summary>The states of spans that are not "Active".</summary>
        public Dictionary<string, string> States { get; } = [];

        public Dictionary<string, string> Origins { get; } = [];

        public bool ListsEverySource { get; set; } = true;

        public bool RefusesSteps { get; set; }

        public bool FindsNothing { get; set; }

        /// <summary>How many lookups are answered before every one finds nothing.</summary>
        public int FindsNothingAfter { get; set; } = int.MaxValue;

        public bool OpenSpans { get; set; }

        public List<string> Lookups { get; } = [];

        public List<string> Requests { get; } = [];

        public string Add(CopiedRowKind kind, DateTime at, StateSpanCategory category, string? source)
        {
            var id = Guid.CreateVersion7().ToString();
            _rows.Add(new Row(kind, id, at, category, source));
            return id;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Answer(request.RequestUri!));

        private HttpResponseMessage Answer(Uri uri)
        {
            Requests.Add(uri.ToString());
            var query = HttpUtility.ParseQueryString(uri.Query);
            var path = uri.AbsolutePath;
            if (path.EndsWith("/all-sources", StringComparison.Ordinal))
            {
                var steps = path == NocturneRemoteConstants.StepsOfEverySource;
                if (steps && RefusesSteps)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = Json("'stepcount.read'") };
                return ListsEverySource
                    ? Series(steps ? CopiedRowKind.StepCount : CopiedRowKind.HeartRate, query)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return path switch
            {
                NocturneRemoteConstants.HeartRate => Series(CopiedRowKind.HeartRate, query),
                NocturneRemoteConstants.StateSpans => Page(
                    Between(CopiedRowKind.StateSpan, query["from"], query["to"])
                        .Where(row => query["category"] is not { } category || row.Category.ToString() == category), query),
                NocturneRemoteConstants.SleepSessions => Page(Between(CopiedRowKind.SleepSession, query["from"], query["to"]), query),
                NocturneRemoteConstants.Foods => Ok(Listed(CopiedRowKind.Food)
                    .Skip(int.Parse(query["skip"]!, CultureInfo.InvariantCulture)).Take(int.Parse(query["count"]!, CultureInfo.InvariantCulture)).Select(Wire)),
                NocturneRemoteConstants.ProfileActivations => Applied(Time(query["from"])!.Value, Time(query["to"]) ?? DateTime.MaxValue),
                NocturneRemoteConstants.PatientInsulins
                    or NocturneRemoteConstants.PatientDevices => Ok(Array.Empty<object>()),
                "/api/v1/devicestatus.json" => query["find[_id]"] is { } id
                    ? Ok(Find(id) is { } found ? new[] { Wire(found) } : [])
                    : Ok(Between(CopiedRowKind.DeviceStatus, query["find[created_at][$gte]"], query["find[created_at][$lte]"])
                        .Take(int.Parse(query["count"]!, CultureInfo.InvariantCulture)).Select(Wire)),
                _ when path.LastIndexOf('/') is var slash && Guid.TryParse(path[(slash + 1)..], out _) => Lookup(path[(slash + 1)..]),
                _ => Page([], query),
            };
        }

        /// <summary>The switches in force at some moment of the range, each until the next one or as <see cref="Lasting"/> says.</summary>
        private HttpResponseMessage Applied(DateTime from, DateTime to)
        {
            var rows = Listed(CopiedRowKind.ProfileActivation).Reverse().ToList();
            return Ok(rows.Zip(rows.Skip(1).Select(next => (DateTime?)next.At).Append(null), (row, end) =>
                    (Row: row, End: Lasting.TryGetValue(row.Id, out var hours) ? row.At.AddHours(hours ?? 24 * 365) : end))
                .Where(shown => shown.Row.At <= to && (shown.End is null || shown.End > from))
                .Select(shown => new
                {
                    id = shown.Row.Id,
                    baseProfileName = "Day",
                    percentage = 100,
                    startMills = shown.Row.At.ToMills(),
                    endMills = shown.End?.ToMills(),
                }));
        }

        private HttpResponseMessage Lookup(string id) =>
            Failing.Contains(id) ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : Find(id) is { } found ? Ok(found.Kind == CopiedRowKind.SleepSession ? Whole(found) : Wire(found))
            : new HttpResponseMessage(HttpStatusCode.NotFound);

        private Row? Find(string id)
        {
            Lookups.Add(id);
            return FindsNothing || Lookups.Count > FindsNothingAfter || (HiddenAreNotFound && Hidden.Contains(id)) ? null : _rows.Find(row => row.Id == id);
        }

        private IEnumerable<Row> Listed(CopiedRowKind kind) =>
            _rows.Where(row => row.Kind == kind && !Hidden.Contains(row.Id)).OrderByDescending(row => row.At);

        private IEnumerable<Row> Between(CopiedRowKind kind, string? from, string? to) =>
            Listed(kind).Where(row => row.At >= (Time(from) ?? DateTime.MinValue) && row.At <= (Time(to) ?? DateTime.MaxValue));

        private HttpResponseMessage Series(CopiedRowKind kind, System.Collections.Specialized.NameValueCollection query) =>
            Ok(Listed(kind).Where(row => row.At >= Time(query["from"]) && row.At < Time(query["to"])).OrderBy(row => row.At)
                .Take(int.Parse(query["count"]!, CultureInfo.InvariantCulture)).Select(Wire));

        /// <summary>A night as the read by id gives it, with the stages its list leaves out.</summary>
        private static object Whole(Row row) => new
        {
            id = row.Id,
            startTime = row.At,
            endTime = row.At.AddHours(8),
            stages = new[] { new { stage = "Deep", startTime = row.At, endTime = row.At.AddHours(1) } },
        };

        private object Wire(Row row) => row.Kind switch
        {
            CopiedRowKind.StateSpan => new
            {
                id = row.Id,
                category = row.Category.ToString(),
                state = States.GetValueOrDefault(row.Id, "Active"),
                startTimestamp = row.At,
                endTimestamp = OpenSpans ? null : Lasting.TryGetValue(row.Id, out var hours) ? (hours is { } h ? row.At.AddHours(h) : null) : (DateTime?)row.At.AddMinutes(30),
            },
            CopiedRowKind.SleepSession => new { id = row.Id, startTime = row.At, endTime = row.At.AddHours(8) },
            CopiedRowKind.Food => new { _id = row.Id, name = "Rice" },
            CopiedRowKind.DeviceStatus => new { _id = row.Id, created_at = row.At.ToString("o", CultureInfo.InvariantCulture) },
            _ => new
            {
                _id = row.Id,
                timestamp = row.At,
                bpm = 70,
                metric = 10,
                data_source = row.Source,
                originSource = Origins.GetValueOrDefault(row.Id),
                syncIdentifier = Sync.GetValueOrDefault(row.Id),
            },
        };

        private HttpResponseMessage Page(IEnumerable<Row> rows, System.Collections.Specialized.NameValueCollection query)
        {
            var limit = int.Parse(query["limit"] ?? "50", CultureInfo.InvariantCulture);
            var offset = int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture);
            var all = rows.ToList();
            return Ok(new { data = all.Skip(offset).Take(limit).Select(Wire), pagination = new { limit, offset, total = all.Count } });
        }

        private static DateTime? Time(string? value) =>
            value is null ? null : DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

        private static HttpResponseMessage Ok(object body) =>
            new(HttpStatusCode.OK) { Content = Json(JsonSerializer.Serialize(body)) };

        private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    }
}
