using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The fingerprint of an entry and of an activity: every value a user can change counts, and what Nightscout
/// rewrites or stamps as it stores the document does not. Then what a row keeps of the sends of its record,
/// which a pull compares with.
/// </summary>
[Trait("Category", "Unit")]
public class WriteBackFingerprintTests
{
    private static string Entry(string fields) => WriteBackFingerprint.Of(
        JsonSerializer.Deserialize<Entry>($$"""{"date":1764576000000{{(fields.Length > 0 ? "," : "")}}{{fields}}}""")!);

    private static string Activity(string fields, string time = "\"timestamp\":1764576000000") => WriteBackFingerprint.Of(
        JsonSerializer.Deserialize<Activity>($$"""{{{time}}{{(fields.Length > 0 && time.Length > 0 ? "," : "")}}{{fields}}}""")!);

    [Fact]
    public void An_unread_dose_is_neither_a_removed_one_nor_another_unread_one() =>
        new[] { UnreadDoses.None, UnreadDoses.Insulin, UnreadDoses.Carbs, UnreadDoses.Rate }
            .Select(unread => WriteBackFingerprint.Of(new Treatment { Mills = 1, EventType = "Meal Bolus", UnreadDoses = unread }))
            .Should().OnlyHaveUniqueItems();

    [Theory]
    [InlineData("\"type\":\"mbg\"", "\"type\":\"cal\"")]
    [InlineData("\"sgv\":120", "\"sgv\":121")]
    [InlineData("\"mgdl\":120", "\"mgdl\":121")]
    [InlineData("\"mbg\":120", "\"mbg\":121")]
    [InlineData("\"direction\":\"Flat\"", "\"direction\":\"SingleUp\"")]
    [InlineData("\"trend\":4", "\"trend\":3")]
    [InlineData("\"trendRate\":0.5", "\"trendRate\":1.5")]
    [InlineData("\"trendRate\":-0.5", "\"trendRate\":-1.5")]
    [InlineData("\"delta\":2", "\"delta\":3")]
    [InlineData("\"delta\":-3", "\"delta\":-5")]
    [InlineData("\"noise\":1", "\"noise\":2")]
    [InlineData("\"filtered\":1", "\"filtered\":2")]
    [InlineData("\"unfiltered\":1", "\"unfiltered\":2")]
    [InlineData("\"rssi\":1", "\"rssi\":2")]
    [InlineData("\"slope\":1", "\"slope\":2")]
    [InlineData("\"intercept\":1", "\"intercept\":2")]
    [InlineData("\"scale\":1", "\"scale\":2")]
    [InlineData("\"device\":\"a\"", "\"device\":\"b\"")]
    [InlineData("\"notes\":\"a\"", "\"notes\":\"b\"")]
    [InlineData("\"isValid\":false", "\"isValid\":true")]
    public void A_changed_value_of_an_entry_changes_its_fingerprint(string before, string after)
    {
        Entry(before).Should().NotBe(Entry(after));
        Entry(before).Should().Be(Entry(before));
    }

    /// <summary>A relative temporary basal can carry no rate, so its percent alone tells two of them apart.</summary>
    [Theory]
    [InlineData(-50, -30)]
    [InlineData(30, 50)]
    public void A_changed_percent_of_a_temp_basal_changes_its_fingerprint(double before, double after)
    {
        TempBasal(before).Should().NotBe(TempBasal(after));

        static string TempBasal(double percent) => WriteBackFingerprint.Of(
            new Treatment { Mills = 1764576000000, EventType = "Temp Basal", Duration = 30, Percent = percent });
    }

    [Fact]
    public void Every_value_of_an_entry_has_a_place_of_its_own() =>
        new[] { "sgv", "mgdl", "mbg", "delta", "filtered", "unfiltered", "slope", "intercept", "scale" }
            .Select(field => Entry($"\"{field}\":100")).Should().OnlyHaveUniqueItems();

    [Fact]
    public void The_quality_and_state_of_a_sensor_count()
    {
        var plain = new Entry { Mills = 1, Sgv = 120 };
        string[] all =
        [
            WriteBackFingerprint.Of(plain),
            WriteBackFingerprint.Of(new Entry { Mills = 1, Sgv = 120, Quality = "a" }),
            WriteBackFingerprint.Of(new Entry { Mills = 1, Sgv = 120, SensorStatus = "a" }),
            WriteBackFingerprint.Of(new Entry { Mills = 1, Sgv = 120, OutsideSensorRange = "a" }),
            WriteBackFingerprint.Of(new Entry { Mills = 2, Sgv = 120 }),
        ];

        all.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("\"sgv\":120", "\"sgv\":120.0,\"dateString\":\"2026-12-01T08:00:00Z\",\"sysTime\":\"2026-12-01T08:00:00.000Z\",\"utcOffset\":60")]
    [InlineData("\"type\":\"sgv\"", "\"type\":\"SGV\",\"isValid\":true")]
    public void What_Nightscout_rewrites_in_an_entry_leaves_its_fingerprint(string sent, string stored) =>
        Entry(stored).Should().Be(Entry(sent));

    [Theory]
    [InlineData("\"type\":\"a\"", "\"type\":\"b\"")]
    [InlineData("\"duration\":1", "\"duration\":2")]
    [InlineData("\"description\":\"a\"", "\"description\":\"b\"")]
    [InlineData("\"intensity\":\"a\"", "\"intensity\":\"b\"")]
    [InlineData("\"notes\":\"a\"", "\"notes\":\"b\"")]
    [InlineData("\"enteredBy\":\"a\"", "\"enteredBy\":\"b\"")]
    [InlineData("\"distance\":1", "\"distance\":2")]
    [InlineData("\"distanceUnits\":\"a\"", "\"distanceUnits\":\"b\"")]
    [InlineData("\"energy\":1", "\"energy\":2")]
    [InlineData("\"energyUnits\":\"a\"", "\"energyUnits\":\"b\"")]
    [InlineData("\"name\":\"a\"", "\"name\":\"b\"")]
    [InlineData("\"calories\":1", "\"calories\":2")]
    [InlineData("\"calories\":1", "\"kilojoules\":1")]
    [InlineData("\"calories\":1", "\"calories\":\"1\"")]
    [InlineData("\"laps\":[1,2]", "\"laps\":[2,1]")]
    [InlineData("\"laps\":[1,null]", "\"laps\":[1]")]
    [InlineData("\"zones\":{\"a\":1}", "\"zones\":{\"a\":2}")]
    [InlineData("\"zones\":{\"a\":1}", "\"zones\":{\"b\":1}")]
    [InlineData("\"zones\":{\"a\":null}", "\"zones\":{}")]
    public void A_changed_value_of_an_activity_changes_its_fingerprint(string before, string after) =>
        Activity(before).Should().NotBe(Activity(after));

    [Theory]
    [InlineData("\"calories\":120.50,\"a\":1", "\"a\":1.0,\"calories\":120.5")]
    [InlineData("\"zones\":{\"a\":1,\"b\":[2.0]}", "\"zones\":{\"b\":[2],\"a\":1.0}")]
    [InlineData("\"duration\":30", "\"duration\":30.0,\"gone\":null")]
    [InlineData("\"duration\":30", "\"duration\":30,\"identifier\":\"k\",\"srvModified\":1,\"srvCreated\":1,\"sysTime\":\"t\",\"isValid\":true")]
    [InlineData("\"duration\":30", "\"duration\":30,\"created_at\":\"2026-12-17T08:00:00.000Z\"")]
    public void What_Nightscout_respells_or_stamps_in_an_activity_leaves_its_fingerprint(string sent, string stored) =>
        Activity(stored).Should().Be(Activity(sent));

    [Fact]
    public void An_activity_with_no_time_of_its_own_goes_by_its_created_at() =>
        Activity("\"created_at\":\"2025-12-01T08:00:00.000Z\"", time: "")
            .Should().Be(Activity("\"created_at\":\"2025-12-01T09:00:00+01:00\"", time: ""))
            .And.NotBe(Activity("\"created_at\":\"2025-12-01T08:05:00.000Z\"", time: ""));

    /// <summary>
    /// A row keeps the fingerprint of what was sent and compares every later pull with it, also after an upgrade,
    /// so the fingerprint of a document stays what it was.
    /// </summary>
    [Fact]
    public void An_entrys_fingerprint_stays_what_it_was() =>
        Entry("\"type\":\"sgv\",\"sgv\":120,\"direction\":\"Flat\",\"isValid\":false").Should().Be("46f363dcc6646f5b8e9e4ae9fc7fb7464f9d696c387a7b28a19dc3a92b134f4f");

    /// <inheritdoc cref="An_entrys_fingerprint_stays_what_it_was"/>
    [Fact]
    public void An_activitys_fingerprint_stays_what_it_was() =>
        Activity("\"type\":\"running\",\"duration\":30,\"zones\":{\"z\":null,\"y\":[1.5,null,\"x\"]},\"b\":2,\"a\":true")
            .Should().Be("e2290e2ed576deb890ca151a88afda8a290421f639ec897ae221fd69fd088b42");

    private static readonly DateTimeOffset Now = new(2026, 11, 17, 8, 0, 0, TimeSpan.Zero);

    private static IEnumerable<string[]> SendsOf(string? stored) => WriteBackFingerprint.Sends(stored!);

    [Fact]
    public void WhatARowStores_NamesEachDocumentItsRecordWentAs()
    {
        var stored = WriteBackFingerprint.Stored(["bolus-half", "carbs-half"]);

        WriteBackFingerprint.MayBeSent(stored, "bolus-half", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, "carbs-half", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, "edited", Now).Should().BeFalse();
        SendsOf(stored).Should().BeEquivalentTo(new[] { new[] { "bolus-half", "carbs-half" } });
    }

    [Fact]
    public void ASendBegun_IsAddedOnlyToARowThatKeepsAnAcceptedOne()
    {
        WriteBackFingerprint.Sending(null, ["b", "c"], Now).Should().BeNull();
        WriteBackFingerprint.Sending(null, ["b", "c"], Now, "").Should().BeNull();

        var sending = WriteBackFingerprint.Sending("w", ["b", "c"], Now);

        WriteBackFingerprint.MayBeSent(sending!, "c", Now).Should().BeTrue();
        SendsOf(sending).Should().BeEquivalentTo(new[] { new[] { "w" }, ["b", "c"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.Sending(sending, ["b", "c"], Now).Should().Be(sending);
        WriteBackFingerprint.Sending("w", ["w"], Now).Should().Be("w");
    }

    /// <summary>
    /// An edit written onto a held upstream copy stays here whatever upstream answers: until it is
    /// accepted, and after a refusal, a pull of that copy is an echo, and a copy changed upstream is not.
    /// </summary>
    [Fact]
    public void ASendThatReplacesACopy_KeepsThatCopyAsAnEcho_OnARowThatKeepsNothing()
    {
        var sending = WriteBackFingerprint.Sending(null, ["e"], Now, "o");

        SendsOf(sending).Should().BeEquivalentTo(new[] { new[] { "o" }, ["e"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.MayBeSent(sending!, "o", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(sending!, "e", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(sending!, "changed upstream", Now).Should().BeFalse();
        WriteBackFingerprint.Sending(null, ["o"], Now, "o").Should().Be(WriteBackFingerprint.NoSendAccepted + "o");

        var accepted = WriteBackFingerprint.Accepted(sending, ["e"], Now);
        SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "e" } });
        WriteBackFingerprint.MayBeSent(accepted, "o", Now).Should().BeTrue();
        WriteBackFingerprint.Accepted(null, ["e"], Now, "o").Should().Be(accepted);
    }

    /// <summary>
    /// The copy an edit was to replace is the uploader's document, not one Nocturne wrote: a row that keeps
    /// only it has had no send accepted until upstream accepts one, though a pull of it is an echo throughout.
    /// </summary>
    [Fact]
    public void ARowThatKeepsOnlyTheCopiesAnEditReplaces_HasNoSendAccepted_UntilUpstreamAcceptsOne()
    {
        WriteBackFingerprint.SendAccepted(null).Should().BeFalse();
        WriteBackFingerprint.SendAccepted("w").Should().BeTrue();

        var sending = WriteBackFingerprint.Sending(null, ["e"], Now, "o");
        WriteBackFingerprint.SendAccepted(sending).Should().BeFalse();
        var again = WriteBackFingerprint.Sending(sending, ["f"], Now, "o x");
        WriteBackFingerprint.SendAccepted(again).Should().BeFalse();
        SendsOf(again).Should().BeEquivalentTo(new[] { new[] { "o" }, ["e"], ["f"] }, o => o.WithStrictOrdering());
        foreach (var held in (string[])["o", "x", "e", "f"])
            WriteBackFingerprint.MayBeSent(again!, held, Now).Should().BeTrue(held);

        var accepted = WriteBackFingerprint.Accepted(again, ["f"], Now);
        WriteBackFingerprint.SendAccepted(accepted).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(accepted, "o", Now).Should().BeTrue();
        WriteBackFingerprint.SendAccepted(WriteBackFingerprint.Sending(accepted, ["g"], Now, "f")).Should().BeTrue();
        WriteBackFingerprint.SendAccepted(WriteBackFingerprint.Accepted(null, ["e"], Now, "o")).Should().BeTrue();
    }

    /// <summary>
    /// A pull that applies an edit made upstream makes it the confirmed send, but Nocturne wrote none of it, so
    /// whether upstream accepted a send of Nocturne's stays what it was for the record, on a row the edit wrote
    /// too.
    /// </summary>
    [Fact]
    public void AnAppliedUpstreamEdit_LeavesWhetherASendWasAccepted()
    {
        var refused = WriteBackFingerprint.Sending(null, ["e"], Now, "o");
        var applied = WriteBackFingerprint.Applied(refused, ["y"], Now, recordAccepted: false);

        WriteBackFingerprint.SendAccepted(applied).Should().BeFalse();
        SendsOf(applied).Should().BeEquivalentTo(new[] { new[] { "y" }, ["e"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.MayBeSent(applied, "o", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(applied, "x", Now).Should().BeFalse();

        WriteBackFingerprint.Applied("w", ["y"], Now, recordAccepted: true).Should().Be(WriteBackFingerprint.Accepted("w", ["y"], Now));

        var unkept = WriteBackFingerprint.Applied(null, ["y"], Now, recordAccepted: false);
        WriteBackFingerprint.SendAccepted(unkept).Should().BeFalse();
        SendsOf(unkept).Should().BeEquivalentTo(new[] { new[] { "y" } });
        WriteBackFingerprint.SendAccepted(WriteBackFingerprint.Accepted(applied, ["f"], Now)).Should().BeTrue();

        var written = WriteBackFingerprint.Applied(null, ["y"], Now, recordAccepted: true);
        written.Should().Be(WriteBackFingerprint.Accepted(null, ["y"], Now));
        WriteBackFingerprint.SendAccepted(written).Should().BeTrue();

        WriteBackFingerprint.SendAccepted(WriteBackFingerprint.Applied("w", ["y"], Now, recordAccepted: false))
            .Should().BeTrue("upstream accepted a send after the pull planned the edit");
    }

    /// <summary>A row whose content went in another record's document says so until a send writes its own, and never again after.</summary>
    [Fact]
    public void ACarriedSend_IsNoneOfTheRowsOwn_UntilOneIs()
    {
        var carried = WriteBackFingerprint.Accepted(null, ["m"], Now, carried: true);
        WriteBackFingerprint.SendAccepted(carried).Should().BeTrue();
        WriteBackFingerprint.OwnSendAccepted(carried).Should().BeFalse();
        SendsOf(carried).Should().BeEquivalentTo(new[] { new[] { "m" } });
        WriteBackFingerprint.OwnSendAccepted(WriteBackFingerprint.Accepted(WriteBackFingerprint.Sending(null, ["m"], Now, "o"), ["m"], Now, carried: true))
            .Should().BeFalse("the edit upstream refused before says nothing of an own send");

        foreach (var still in (string?[])
            [
                WriteBackFingerprint.Sending(carried, ["n"], Now),
                WriteBackFingerprint.Applied(carried, ["y"], Now, recordAccepted: true),
                WriteBackFingerprint.Accepted(carried, ["n"], Now, carried: true),
            ])
        {
            WriteBackFingerprint.SendAccepted(still).Should().BeTrue();
            WriteBackFingerprint.OwnSendAccepted(still).Should().BeFalse();
        }

        var own = WriteBackFingerprint.Accepted(carried, ["n"], Now);
        WriteBackFingerprint.OwnSendAccepted(own).Should().BeTrue();
        WriteBackFingerprint.OwnSendAccepted(WriteBackFingerprint.Accepted(own, ["m"], Now, carried: true)).Should().BeTrue();
        WriteBackFingerprint.OwnSendAccepted(null).Should().BeFalse();
    }

    /// <summary>
    /// A pull that read the document before its removal brings an echo. Found there an hour later it is a new document,
    /// as when an app wrote it there again.
    /// </summary>
    [Fact]
    public void ARemovedDocument_IsHeldNoMore_AndIsAnEchoForAnHour()
    {
        var kept = WriteBackFingerprint.Sending(WriteBackFingerprint.Accepted(null, ["a b"], Now), ["c"], Now);

        var removed = WriteBackFingerprint.Removed(kept!, Now);

        WriteBackFingerprint.SendAccepted(removed).Should().BeFalse();
        SendsOf(removed).Should().BeEmpty();
        foreach (var fingerprint in (string[])["a", "b", "c"])
        {
            WriteBackFingerprint.MayBeSent(removed, fingerprint, Now).Should().BeTrue();
            WriteBackFingerprint.MayBeSent(removed, fingerprint, Now + WriteBackFingerprint.EarlierSendLife).Should().BeFalse();
        }

        var sentAgain = WriteBackFingerprint.Accepted(WriteBackFingerprint.Sending(removed, ["d"], Now), ["d"], Now);
        WriteBackFingerprint.OwnSendAccepted(sentAgain).Should().BeTrue();
        SendsOf(sentAgain).Should().BeEquivalentTo(new[] { new[] { "d" } });
    }

    /// <summary>
    /// The copies upstream holds of one record apart (by its id and by its identifier) are each a send of their own,
    /// so a row that keeps only them is not read as a split meal, while the two halves of a split meal stay one send.
    /// </summary>
    [Fact]
    public void TheCopiesAnEditReplaces_AreEachASend_AndTheHalvesOfASplitMealOne()
    {
        var copies = WriteBackFingerprint.Replaced([["a"], ["b"]]);
        var halves = WriteBackFingerprint.Replaced([["b", "c"]]);

        SendsOf(WriteBackFingerprint.Sending(null, ["e"], Now, copies))
            .Should().BeEquivalentTo(new[] { new[] { "a" }, ["b"], ["e"] }, o => o.WithStrictOrdering());
        SendsOf(WriteBackFingerprint.Sending(null, ["e"], Now, halves))
            .Should().BeEquivalentTo(new[] { new[] { "b", "c" }, ["e"] }, o => o.WithStrictOrdering());

        var unheld = WriteBackFingerprint.Sending("w", ["e"], Now, copies);
        SendsOf(unheld).Should().BeEquivalentTo(new[] { new[] { "w" }, ["e"] }, o => o.WithStrictOrdering());
        foreach (var copy in (string[])["a", "b"])
        {
            WriteBackFingerprint.MayBeSent(unheld!, copy, Now).Should().BeTrue(copy);
            WriteBackFingerprint.MayBeSent(unheld!, copy, Now + WriteBackFingerprint.EarlierSendLife).Should().BeFalse(copy);
        }

        foreach (var accepted in (string[])[
            WriteBackFingerprint.Accepted(null, ["e"], Now, copies),
            WriteBackFingerprint.Accepted(WriteBackFingerprint.Sending(null, ["e"], Now, copies), ["e"], Now)])
        {
            SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "e" } }, o => o.WithStrictOrdering());
            foreach (var copy in (string[])["a", "b"])
                WriteBackFingerprint.MayBeSent(accepted, copy, Now).Should().BeTrue(copy);
        }
    }

    [Fact]
    public void ACopyASendReplaces_ThatTheRowDoesNotHold_BecomesAnEarlierSend()
    {
        var sending = WriteBackFingerprint.Sending("w", ["e"], Now, "o");

        SendsOf(sending).Should().BeEquivalentTo(new[] { new[] { "w" }, ["e"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.MayBeSent(sending!, "o", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(sending!, "o", Now + WriteBackFingerprint.EarlierSendLife).Should().BeFalse();
        WriteBackFingerprint.Sending(sending, ["e"], Now, "o").Should().Be(sending);
        WriteBackFingerprint.Sending("w", ["w"], Now, "w").Should().Be("w");

        var split = WriteBackFingerprint.Sending(WriteBackFingerprint.Sending(null, ["e"], Now, "b"), ["e"], Now, "b c");
        foreach (var held in (string[])["b", "c", "e"])
            WriteBackFingerprint.MayBeSent(split!, held, Now).Should().BeTrue(held);
    }

    [Fact]
    public void ASendBegunAgain_BecomesTheLatest_SoAcceptingItLetsGoOfThoseBegunBefore()
    {
        var split = WriteBackFingerprint.Sending("w", ["b", "c"], Now);

        var resent = WriteBackFingerprint.Sending(split, ["w"], Now);

        SendsOf(resent).Should().BeEquivalentTo(new[] { new[] { "w" }, ["b", "c"], ["w"] }, o => o.WithStrictOrdering());
        var accepted = WriteBackFingerprint.Accepted(resent, ["w"], Now);
        SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "w" } });
        WriteBackFingerprint.MayBeSent(accepted, "b", Now).Should().BeTrue();

        var reordered = WriteBackFingerprint.Sending(WriteBackFingerprint.Sending(split, ["x"], Now), ["b", "c"], Now);
        SendsOf(WriteBackFingerprint.Accepted(reordered, ["b", "c"], Now))
            .Should().BeEquivalentTo(new[] { new[] { "b", "c" } });
    }

    [Fact]
    public void AnAcceptedSend_KeepsThoseBegunAfter_AndKeepsTheRestAsEarlierSends()
    {
        var stored = WriteBackFingerprint.Sending(WriteBackFingerprint.Sending(
            WriteBackFingerprint.Sending("w", ["x"], Now), ["b", "c"], Now), ["y"], Now);

        var accepted = WriteBackFingerprint.Accepted(stored, ["b", "c"], Now);
        SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "b", "c" }, ["y"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.MayBeSent(accepted, "w", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(accepted, "x", Now).Should().BeTrue();

        SendsOf(WriteBackFingerprint.Accepted(stored, ["edited"], Now))
            .Should().BeEquivalentTo(new[] { new[] { "edited" }, ["x"], ["b", "c"], ["y"] }, o => o.WithStrictOrdering());
        WriteBackFingerprint.Accepted(null, ["b", "c"], Now).Should().Be(WriteBackFingerprint.Stored(["b", "c"]));
        SendsOf(WriteBackFingerprint.Accepted(stored, ["y"], Now)).Should().BeEquivalentTo(new[] { new[] { "y" } });
    }

    [Fact]
    public void AcceptingTheLastOfThreeSends_MakesTheFirstTwoEarlierSends()
    {
        var stored = WriteBackFingerprint.Sending(WriteBackFingerprint.Sending("w", ["a"], Now), ["b"], Now);

        var accepted = WriteBackFingerprint.Accepted(stored, ["b"], Now);

        SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "b" } });
        foreach (var earlier in (string[])["w", "a"])
        {
            WriteBackFingerprint.MayBeSent(accepted, earlier, Now).Should().BeTrue(earlier);
            WriteBackFingerprint.MayBeSent(accepted, earlier, Now + WriteBackFingerprint.EarlierSendLife).Should().BeFalse(earlier);
        }

        var unbegun = WriteBackFingerprint.Accepted(stored, ["c"], Now);
        WriteBackFingerprint.MayBeSent(unbegun, "w", Now).Should().BeTrue("the confirmed send a send never begun replaces stays an echo");
    }

    [Fact]
    public void TheSendAnAcceptedOneReplaced_StaysAnEcho_UntilItsLifeEnds()
    {
        var accepted = WriteBackFingerprint.Accepted(WriteBackFingerprint.Sending("w", ["w2"], Now), ["w2"], Now);

        SendsOf(accepted).Should().BeEquivalentTo(new[] { new[] { "w2" } });
        WriteBackFingerprint.MayBeSent(accepted, "w", Now + WriteBackFingerprint.EarlierSendLife - TimeSpan.FromSeconds(1))
            .Should().BeTrue();
        WriteBackFingerprint.MayBeSent(accepted, "w", Now + WriteBackFingerprint.EarlierSendLife).Should().BeFalse();

        var later = Now + WriteBackFingerprint.EarlierSendLife;
        WriteBackFingerprint.Accepted(accepted, ["w3"], later)
            .Should().Be(WriteBackFingerprint.Accepted(WriteBackFingerprint.Stored(["w2"]), ["w3"], later));
        WriteBackFingerprint.Sending(accepted, ["w2"], later)
            .Should().Be(accepted, "a send the row already keeps changes nothing, so the row is not written");
    }

    [Fact]
    public void AnAcceptedSend_ReadsWhatTheRowKeeps_NotWhatItReplaced_WhenItKeepsSomething() =>
        WriteBackFingerprint.Accepted("w", ["e"], Now, "o").Should().Be(WriteBackFingerprint.Accepted("w", ["e"], Now));

    [Fact]
    public void AnEarlierSendLetGoBeforeItsLifeEnds_MakesEveryCopyAnEcho_UntilIt()
    {
        var stored = "s0";
        for (var i = 1; i <= WriteBackFingerprint.MaxEarlierSends + 1; i++)
            stored = WriteBackFingerprint.Accepted(stored, [$"s{i}"], Now + TimeSpan.FromSeconds(i));

        var lostAt = Now + TimeSpan.FromSeconds(1) + WriteBackFingerprint.EarlierSendLife;
        WriteBackFingerprint.MayBeSent(stored, "s1", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, "an upstream edit", lostAt - TimeSpan.FromSeconds(1)).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored, "an upstream edit", lostAt).Should().BeFalse();
        SendsOf(stored).Should().BeEquivalentTo(new[] { new[] { $"s{WriteBackFingerprint.MaxEarlierSends + 1}" } });

        var oneMoreLost = WriteBackFingerprint.Accepted(
            stored, ["last"], Now + TimeSpan.FromSeconds(WriteBackFingerprint.MaxEarlierSends + 2));
        WriteBackFingerprint.MayBeSent(oneMoreLost, "an upstream edit", lostAt)
            .Should().BeTrue("the send let go last was replaced a second later");
        WriteBackFingerprint.MayBeSent(oneMoreLost, "an upstream edit", lostAt + TimeSpan.FromSeconds(1)).Should().BeFalse();
    }

    [Fact]
    public void SendsNeverConfirmed_KeepTheAcceptedOne_AndTheLatestOfTheRest_AndTheOthersStayEchoes()
    {
        string? stored = "w";
        for (var i = 0; i < WriteBackFingerprint.MaxUnconfirmedSends + 3; i++)
            stored = WriteBackFingerprint.Sending(stored, [$"s{i}"], Now);

        var sends = SendsOf(stored).Select(s => s.Single()).ToList();
        sends.Should().HaveCount(WriteBackFingerprint.MaxUnconfirmedSends + 1);
        sends[0].Should().Be("w");
        sends[^1].Should().Be($"s{WriteBackFingerprint.MaxUnconfirmedSends + 2}");
        WriteBackFingerprint.MayBeSent(stored!, "s0", Now).Should().BeTrue();
        WriteBackFingerprint.MayBeSent(stored!, "an upstream edit", Now).Should().BeFalse();
    }

    [Theory]
    [InlineData("a|x@b")]
    [InlineData("a|@b")]
    [InlineData("a|b")]
    [InlineData("a|99999999999999999999@b")]
    [InlineData("a|-5@b")]
    [InlineData("a||soon")]
    [InlineData("a|1@b|99999999999999999999")]
    public void AStoredValueThatCannotBeRead_KeepsItsSends_AndMakesEveryCopyAnEchoForOneLife(string stored)
    {
        WriteBackFingerprint.Sends(stored).Should().ContainSingle().Which.Should().Equal("a");
        WriteBackFingerprint.MayBeSent(stored, "an upstream edit", Now).Should().BeTrue();

        var rewritten = WriteBackFingerprint.Accepted(stored, ["c"], Now);
        WriteBackFingerprint.Sends(rewritten).First().Should().Equal("c");
        WriteBackFingerprint.MayBeSent(rewritten, "an upstream edit", Now + WriteBackFingerprint.EarlierSendLife - TimeSpan.FromSeconds(1))
            .Should().BeTrue();
        WriteBackFingerprint.MayBeSent(rewritten, "an upstream edit", Now + WriteBackFingerprint.EarlierSendLife)
            .Should().BeFalse();
    }
}
