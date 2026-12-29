using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// One history of suspends and resumes, told by treatments and by device statuses through the real store, in every
/// order of arrival: the spans or the suspended time <see cref="PumpSuspensionFold"/> promises for each.
/// </summary>
[Trait("Category", "Unit")]
public class PumpSuspensionFoldSequenceTests
{
    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    public enum Source
    {
        Treatments,
        Statuses,
    }

    /// <summary>The histories, each event as its letter and minute, and the suspended time they leave.</summary>
    private static readonly (string[] Events, (int, int)[] Expected)[] NoSuspendRepeated =
    [
        (["S0", "R20", "R40"], [(0, 20)]),
        (["S0", "R40", "S50", "R60"], [(0, 40), (50, 60)]),
    ];

    private static readonly (string[] Events, (int, int)[] Expected)[] ASuspendRepeated =
    [
        (["S0", "S20", "R40"], [(0, 40)]),
        (["S0", "S20", "S30", "R40"], [(0, 40)]),
    ];

    public static TheoryData<Source, string, string> OrdersWithNoSuspendRepeated => Orders(NoSuspendRepeated);

    public static TheoryData<Source, string, string> OrdersWithASuspendRepeated => Orders(ASuspendRepeated);

    [Theory]
    [MemberData(nameof(OrdersWithNoSuspendRepeated))]
    public async Task WithNoSuspendRepeated_EveryOrderGivesTheSameSpans(Source source, string arrivals, string expected)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync(arrivals.Split(' '));

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(OrdersWithASuspendRepeated))]
    public async Task WithASuspendRepeated_EveryOrderGivesTheSameSuspendedTime(Source source, string arrivals, string expected)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync(arrivals.Split(' '));

        Text(Joined(await pump.SuspensionsAsync())).Should().Be(expected);
    }

    /// <summary>
    /// The histories whose late events come in uploads of their own or together: the events stored one by one, the
    /// late ones, and the suspended time they leave.
    /// </summary>
    private static readonly (string[] Stored, string[] Late, (int, int)[] Expected)[] SplitOverUploads =
    [
        (["S0"], ["R20", "R40"], [(0, 20)]),
        (["S0"], ["R40", "S50", "R60"], [(0, 40), (50, 60)]),
        (["S0"], ["S20", "R40"], [(0, 40)]),
        (["S0"], ["S20", "S30", "R40"], [(0, 40)]),
        (["S0", "R60"], ["S50", "S55", "R40"], [(0, 40), (50, 60)]),
        (["S0", "R60", "S50", "S55"], ["R40", "R90"], [(0, 40), (50, 60)]),
        (["S0", "S60", "R90", "S50", "S55"], ["R40", "R57"], [(0, 40), (50, 57), (60, 90)]),
    ];

    /// <summary>
    /// The same, only together. Apart, a suspend that comes with the resume after the suspension and before the one
    /// that cuts it is taken for a new suspension (<see cref="PumpSuspensionFold"/>).
    /// </summary>
    private static readonly (string[] Stored, string[] Late, (int, int)[] Expected)[] InOneUpload =
    [
        (["S0", "R60", "S50"], ["R40", "S45", "R90"], [(0, 40), (45, 60)]),
    ];

    /// <summary>With a suspend and a resume at one instant, which two statuses do not order.</summary>
    private static readonly (string[] Stored, string[] Late, (int, int)[] Expected)[] AtOneInstant =
    [
        (["S0", "S60", "R90", "S50"], ["R40", "S55", "R55"], [(0, 40), (50, 90)]),
    ];

    public static TheoryData<Source, string, string> LateUploads
    {
        get
        {
            var data = new TheoryData<Source, string, string>();
            foreach (var source in Enum.GetValues<Source>())
            {
                Add(source, SplitOverUploads, Splits);
                Add(source, InOneUpload, late => [string.Join(' ', late)]);
            }

            Add(Source.Treatments, AtOneInstant, Splits);
            return data;

            void Add(
                Source source, (string[] Stored, string[] Late, (int, int)[] Expected)[] histories,
                Func<string[], IEnumerable<string>> uploadsOf)
            {
                foreach (var (stored, late, expected) in histories)
                {
                    foreach (var uploads in Permutations(late).SelectMany(uploadsOf))
                        data.Add(source, $"{string.Join(" | ", stored)} | {uploads}", Text(expected));
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(LateUploads))]
    public async Task LateEvents_InAnySplitIntoUploads_GiveTheSameSuspendedTime(Source source, string uploads, string expected)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync(uploads.Split(" | "));

        var spans = await pump.SuspensionsAsync();
        Text(Joined(spans)).Should().Be(expected);
        spans.Zip(spans.Skip(1)).Where(pair => !(pair.First.End <= pair.Second.Start)).Should().BeEmpty("no suspension overlaps the next");
    }

    /// <summary>
    /// The spans of an upload that holds a late resume and other events. A stored suspend opens nothing past the cut,
    /// where a later resume of the upload would end it. At one instant the resume folds first, in either order of the
    /// upload, whether a resume or the store ended the suspension that was cut. A suspend of the upload inside what a
    /// stored suspend opened again adds nothing, and one after that ended opens its own.
    /// </summary>
    [Theory]
    [InlineData("S0 | R60 | S50 | S55 | R40 R90", "0-40 50-60")]
    [InlineData("S0 | R60 | S50 | R40 S45 R90", "0-40 45-60")]
    [InlineData("S0 | S60 | R90 | S50 | R40 S55 R55", "0-40 50-55 55-60 60-90")]
    [InlineData("S0 | S60 | R90 | S50 | R40 R55 S55", "0-40 50-55 55-60 60-90")]
    [InlineData("S0 | R60 | R40 S55 R55", "0-40 55-60")]
    [InlineData("S0 | R60 | R40 R55 S55", "0-40 55-60")]
    [InlineData("S0 | S60 | R90 | S50 | S55 | R40 R57", "0-40 50-55 55-57 60-90")]
    [InlineData("S0 | R80 | S30 | R20 S50 R100", "0-20 30-80")]
    [InlineData("S0 | R80 | S30 | R20 R40 S50", "0-20 30-40 50-80")]
    public async Task ALateUploadOfSeveralEvents_GivesTheseSpans(string uploads, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        await pump.ArriveLateAsync(uploads.Split(" | "));

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A suspend and a resume at one instant, inside a suspension that one dated a day ahead ended. That end has not
    /// happened, so they fold in the order of the upload, inside a cut too, and no suspension runs to it. An end two
    /// minutes ahead of the arrival, as a pump clock that runs fast gives, has happened, so the resume folds first.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 1 S1440 | 30 S20 R20", "0-20 20-20 1440-1440")]
    [InlineData("0 S0 | 100 S1540 | 120 S20 R20", "0-20 1540-open")]
    [InlineData("0 S0 | 100 S1540 | 120 S20 R20 | 130 R125", "0-20 1540-1540")]
    [InlineData("0 S0 | 100 S1540 | 120 R10 S20 R20", "0-10 20-20 1540-open")]
    [InlineData("58 S0 R60 | 59 S30 R30", "0-30 30-60")]
    public async Task ASuspendAndResumeAtOneInstant_ResumeFirstOnlyWhenTheEndAroundThemHasHappened(
        string arrivals, string expected) =>
        Text(await SpansOfAsync(arrivals)).Should().Be(expected);

    /// <summary>
    /// An upload that sends a suspend again whose span a person deleted (<c>DEL</c>). The span stays deleted, and the
    /// suspend ends neither another suspend of the upload nor a stored suspension, in or out of a cut, and does not
    /// cover a stored suspend that opens again inside one.
    /// </summary>
    [Theory]
    [InlineData("20 S20 | DEL S20 | 80 S10 S20 R40", "10-40")]
    [InlineData("120 S0 | 121 S30 | DEL S30 | 122 S60 | 123 R10 S20 S30 R40", "0-10 20-40 60-open")]
    [InlineData("61 R60 | 62 S-20 S20 | DEL S20 | 63 R50 S20 R20 S30", "-20-20 30-50")]
    [InlineData("0 S0 | 20 S20 | DEL S20 | 41 S20 R40", "0-40")]
    [InlineData("20 S20 | DEL S20 | 61 S0 R60 | 62 S30 | 63 R10 S20", "0-10 30-60")]
    public async Task ASuspendWhoseSpanWasDeleted_SentAgain_EndsNoOtherSuspension(string steps, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var step in steps.Split(" | "))
        {
            var (when, events) = (step[..step.IndexOf(' ')], step[(step.IndexOf(' ') + 1)..]);
            if (when == "DEL")
                await pump.DeleteAsync(events);
            else
                await pump.ArriveAsync(int.Parse(when), events);
        }

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A suspend folded late, inside a suspension that ended, runs from that end to its own resume. A later upload with
    /// a resume that cuts that suspension, or a suspend dated in the moved span, takes that time back, and the suspend
    /// opens again at its own time when the cut leaves it uncovered.
    /// </summary>
    [Theory]
    [InlineData("S0 R60 | S50 R90", "0-60 60-90")]
    [InlineData("S0 R60 | S50 R90 | R40", "0-40 50-60")]
    [InlineData("S0 | R60 | S50 | R90 | R40", "0-40 50-60")]
    [InlineData("S0 R60 | S50 R90 | R55", "0-55 60-60")]
    [InlineData("S0 R60 | S50 R90 | S80", "0-60 60-60 80-90")]
    [InlineData("S0 R60 | S50 R90 | S80 | S80 S50", "0-60 60-60 80-90")]
    [InlineData("S0 R60 | S50 R90 | R40 S50", "0-40 50-60")]
    [InlineData("S0 R60 | S50 R90 | S50 R40", "0-40 50-60")]
    [InlineData("S0 R60 | S50 R90 | R40 S70", "0-40 50-60 70-90")]
    [InlineData("S0 R60 | S50 R90 | S70 R40", "0-40 50-60 70-90")]
    [InlineData("S0 R60 | S50 R90 | R40 R55", "0-40 50-55")]
    [InlineData("S0 R60 | S50 R90 | R40 R75", "0-40 50-60")]
    [InlineData("S0 R60 | S55 | S50 R90 | R40 R52", "0-40 50-52 55-60")]
    [InlineData("S0 R60 | S50 R90 | R40 | R40 S50 R90 S0 R60", "0-40 50-60")]
    public async Task ASpanMovedPastASuspension_GivesItsTimeUpWhenALaterRecordContradictsIt(string uploads, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        await pump.ArriveLateAsync(uploads.Split(" | "));

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// The orders in which several uploads leave other suspended time than one upload of the same records, which
    /// <see cref="PumpSuspensionFold"/> names.
    /// </summary>
    [Theory]
    [InlineData("S0 R60 | S50 R90 | S80 | R40", "0-40 60-60 80-90")]
    [InlineData("R70 | S60 | S0 | S40 R80 | R10", "0-10 60-70 70-80")]
    [InlineData("R90 S40 S20 | R100 S30 | S70 R80", "20-40 40-80 90-100")]
    public async Task ASpanMovedPastASuspension_InTheOrdersThatStillDiffer_GivesTheseSpans(string uploads, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        await pump.ArriveLateAsync(uploads.Split(" | "));

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A person deletes the span of a suspend, which is then sent again with a time inside a span that was moved past the
    /// deleted one. It ends nothing. When another suspend comes with it, the moved one gives its time up. When its span is not
    /// deleted, it moves with its suspend, and the one it had covered starts at its own suspend.
    /// </summary>
    [Theory]
    [InlineData("S0", 60, null, "50-80")]
    [InlineData("S0", 60, "S70", "50-50 70-80")]
    [InlineData(null, 60, null, "40-50 60-80")]
    public async Task ASuspendWhoseSpanWasDeleted_MovedIntoAMovedSpan_LeavesItsTime(
        string? deleted, int movedTo, string? beside, string expected)
    {
        using var pump = new Pump(Source.Treatments);
        await pump.ArriveAsync(150, "S0 R50");
        await pump.ArriveAsync(160, "S40 R80");
        if (deleted is not null)
            await pump.DeleteAsync(deleted);

        await pump.EditAsync(170, "S0", movedTo);
        if (beside is not null)
            await pump.ArriveAsync(180, beside);

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>A moved span a person ended keeps its time, whichever record contradicts it.</summary>
    [Theory]
    [InlineData(75, "R40", "0-40 60-75")]
    [InlineData(95, "S80", "0-60 60-95")]
    public async Task ASpanMovedPastASuspension_EndedByHand_KeepsItsTime(int endedAt, string late, string expected)
    {
        using var pump = new Pump(Source.Treatments);
        await pump.ArriveAsync(120, "S0 R60");
        await pump.ArriveAsync(130, "S50 R90");
        await pump.EndByHandAsync(PumpSuspensionSpanKeys.OfDeviceEvent("S50"), endedAt);

        await pump.ArriveAsync(140, late);

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A person sets the end of the first suspension to 70, past the start of a moved span. A late suspend dated in both
    /// opens nothing, so the moved span keeps its time. One dated past 70 opens its own, and a resume that cuts with no
    /// such suspend says the pump was delivering at the moved start, so the moved span gives its time up.
    /// </summary>
    [Theory]
    [InlineData("S0 R60 | S50 R90", "S65", "0-70 60-90")]
    [InlineData("S0 R60 | S50 R90", "S65 S80", "0-70 60-90")]
    [InlineData("S0 R60 | S50 R90", "S80", "0-70 60-60 80-90")]
    [InlineData("S0 | S20 R60 | S50 R90", "R40 S65", "0-70 20-40 60-90")]
    [InlineData("S0 | S20 R60 | S50 R90", "R40", "0-70 20-40 60-60")]
    public async Task ASpanMovedPastASuspension_BesideOneEndedByHand_KeepsTheTimeALateSuspendCannotOpen(
        string uploads, string late, string expected)
    {
        using var pump = new Pump(Source.Treatments);
        await pump.ArriveLateAsync(uploads.Split(" | "));
        await pump.EndByHandAsync(PumpSuspensionSpanKeys.OfDeviceEvent("S0"), at: 70);

        await pump.ArriveAsync(150, late);

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A span that starts later than its suspend because a person set its start (<c>SET</c>) was not moved by the fold, and
    /// keeps its time as one nobody edited does, or as one that followed an edit of its suspend (<c>EDIT</c>). When a resume is
    /// dated at the start a person set, the records say the pump was delivering from there, so it gives the time up.
    /// </summary>
    [Theory]
    [InlineData("S10 R60 | S40", "10-60")]
    [InlineData("S10 R60 | SET S10 20 | S40", "20-60")]
    [InlineData("S10 R60 | EDIT S10 5 | S40", "5-60")]
    [InlineData("S0 | S20 R60 | SET S20 25 | R15", "0-15 25-60")]
    [InlineData("S0 R60 | S50 R90 | SET S50 70 | S80", "0-60 70-90")]
    [InlineData("S0 R60 | SET S0 30 | R30 | S40", "30-30 40-60")]
    public async Task ASpanWhoseStartWasEdited_KeepsItsTime_UnlessAResumeIsDatedThere(string steps, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var (step, i) in steps.Split(" | ").Select((s, i) => (s, i)))
        {
            var arrived = 120 + (10 * i);
            switch (step.Split(' '))
            {
                case ["SET", var suspend, var start]:
                    await pump.StartByHandAsync(suspend, int.Parse(start));
                    break;
                case ["EDIT", var suspend, var at]:
                    await pump.EditAsync(arrived, suspend, int.Parse(at));
                    break;
                default:
                    await pump.ArriveAsync(arrived, step);
                    break;
            }
        }

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// A late suspend before a stored suspend whose span a person deleted (<c>DEL</c>) ends at the first stored resume
    /// after both, or at a suspension or a resume of its upload that comes sooner. With no resume stored it stays open,
    /// as it does when its upload sends such a suspend again before another one.
    /// </summary>
    [Theory]
    [InlineData("20 S20 | DEL S20 | 70 R70 | 80 S10", "10-70")]
    [InlineData("20 S20 | DEL S20 | 70 R70 | 80 S10 | 81 S10", "10-70")]
    [InlineData("20 S20 | DEL S20 | 70 R70 | 80 S10 S40", "10-40 40-70")]
    [InlineData("20 S20 | DEL S20 | 70 R70 | 80 S10 R15", "10-15")]
    [InlineData("20 S20 | DEL S20 | 50 S50 | 70 R70 | 80 S10", "10-50 50-70")]
    [InlineData("20 S20 | DEL S20 | 80 S10", "10-open")]
    [InlineData("20 S20 | DEL S20 | 30 S30 | DEL S30 | 70 R70 | 80 S10 S20", "10-open")]
    public async Task ALateSuspend_BeforeASuspendWhoseSpanWasDeleted_EndsAtTheStoredResumeAfterIt(string steps, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var step in steps.Split(" | "))
        {
            var (when, events) = (step[..step.IndexOf(' ')], step[(step.IndexOf(' ') + 1)..]);
            if (when == "DEL")
                await pump.DeleteAsync(events);
            else
                await pump.ArriveAsync(int.Parse(when), events);
        }

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>
    /// Suspends and resumes that come after a suspend was moved past an ended suspension, or inside a cut that opened
    /// a stored suspend again. The suspended time is that of the records in date order, where a resume dated a day ahead
    /// counts at its arrival.
    /// </summary>
    [Theory]
    [InlineData("150 S30 R90 | 160 S110 R110 | 180 S60", "30-90 110-110")]
    [InlineData("150 R50 S10 R60 | 160 S90 | 170 S60 | 180 S20", "10-50 60-open")]
    [InlineData("150 S20 R80 | 160 S50 R100 | 170 S0 S80 | 180 R10 S70", "0-10 20-100")]
    [InlineData("140 S10 R60 | 150 S30 R80 | 180 R20 S50", "10-20 30-60")]
    [InlineData("140 S20 R50 | 160 S45 R2880 | 170 S60", "20-50 60-160")]
    [InlineData("140 S10 R90 | 150 S60 S120 R110 | 160 S100", "10-90 100-110 120-open")]
    public async Task ALateSuspendOrResume_RunsNoSuspensionPastTheResumeAfterIt(string arrivals, string expected) =>
        Text(Joined(await SpansOfAsync(arrivals))).Should().Be(expected);

    /// <summary>
    /// Statuses (<c>s</c> suspended, <c>r</c> delivering, <c>u</c> not said) beside treatments, some from a pump whose
    /// clock (<c>@</c>) was ahead or behind. A suspension dated ahead leaves the one of the next suspended status its
    /// time, though the time before that status is lost. In these histories a clock that is behind neither loses a suspension nor lets
    /// one run on, and a status that does not say hides none that does.
    /// </summary>
    [Theory]
    [InlineData("1 s0 | 31 r30 | 41 S1440 | 42 r30", "0-30 1440-open")]
    [InlineData("1 s0@180 | 41 r40 | 62 s10", "10-40 180-180")]
    [InlineData("1 s0@180 | 11 s10 | 41 r40", "10-40 180-180")]
    [InlineData("1 r0 | 61 s60 | 71 r70 | 81 s60@50", "60-70")]
    [InlineData("11 s10@80 | 21 r20 | 100 s30", "30-open 80-80")]
    [InlineData("1 r-5 | 11 r10@-50 | 31 s30 | 42 s0", "0-10 30-open")]
    [InlineData("11 s10 | 51 s50 | 121 r20 s90 r120", "10-20 50-120")]
    [InlineData("31 s0 u30 | 81 r50 u80", "0-50")]
    [InlineData("21 u10 r20 | 22 s0", "0-20")]
    [InlineData("51 u5 r50 | 60 s0 s3", "0-50")]
    [InlineData("1 s0 | 71 u70 | 1451 u1450 | 1501 u10 u1500", "0-10")]
    [InlineData("1 s0 | 2881 u2880 | 2882 S1500 | 2886 s2885", "0-1440 1500-open")]
    public async Task StatusesBesideTreatments_AndAPumpClockThatIsWrong_GiveTheseSpans(string arrivals, string expected) =>
        Text(await SpansOfAsync(arrivals)).Should().Be(expected);

    /// <summary>
    /// Only the suspension of a status expires. A delivering status ends a treatment's only when the status before it that
    /// says reports the pump suspended.
    /// </summary>
    [Fact]
    public async Task ATreatmentsSuspension_DoesNotExpire()
    {
        var spans = await SpansOfAsync("1 r0 | 11 S10 | 16 u15 | 1451 u1450 | 1452 r1451");

        Text(spans).Should().Be("10-open");
    }

    /// <summary>
    /// A treatment suspends the pump 39 hours after the last status that said so. No status says that it was suspended
    /// from a day after the first, so the status's suspension ends there, and the treatment's runs on.
    /// </summary>
    [Theory]
    [InlineData("360 s360 | 2700 S2700 | 3600 r3600", "360-1800 2700-3600")]
    [InlineData("360 s360 | 2700 S2700 | 3000 u3000 | 3600 r3600", "360-1800 2700-3000")]
    [InlineData("360 s360 | 2700 S2700 | 3600 r3600 | 3601 r3600", "360-1800 2700-3600")]
    [InlineData("360 s360 | 600 S600 | 3600 r3600", "360-600 600-2040")]
    [InlineData("360 s360 | 2700 S2700 | 2710 R2705 | 3600 r3600", "360-1800 2700-2705")]
    public async Task ATreatmentsSuspendAfterASilence_LeavesTheSilentTimeUnsuspended(string arrivals, string expected) =>
        Text(await SpansOfAsync(arrivals)).Should().Be(expected);

    /// <summary>
    /// A late resume event cuts the suspension that a status ended, at a delivering status, at the next suspension or by
    /// expiry. No status after it suspends that time again: the suspended ones still belong to the suspension that was
    /// cut, and the next one starts at a suspended status after a delivering one.
    /// </summary>
    [Theory]
    [InlineData("1 s0 | 11 s10 | 151 s150 | 161 r160 | 180 R60", "0-60")]
    [InlineData("1 s0 | 11 s10 | 151 s150 | 161 r160 | 180 R60 | 190 r160 | 191 s0 | 192 s150 | 193 r160", "0-60")]
    [InlineData("1 s0 | 11 s10 | 151 s150 | 161 r160 | 180 R60 | 190 s0 s10 s150 r160", "0-60")]
    [InlineData("1 s0 | 11 s10 | 61 R60 | 151 s150 | 161 r160", "0-60")]
    [InlineData("1 s0 | 11 s10 | 151 s150 | 155 R60 | 161 r160 | 171 r170", "0-60")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 171 s170 | 180 R60 | 181 r180", "0-60 170-180")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R60 | 181 R90", "0-60")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R90 | 181 R60", "0-60")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R60 R90", "0-60")]
    [InlineData("1 s0 | 2881 u2880 | 2882 R60", "0-60")]
    [InlineData("70 R60 | 80 s0 s50 r65", "0-60")]
    [InlineData("70 R60 | 310 s0 s50 r300", "0-60")]
    [InlineData("1 S0 | 11 s10 | 161 r160 | 180 R60", "0-60")]
    [InlineData("1 r-5 | 2 S0 | 3 s2 | 8 s7 | 11 R10 | 13 r12", "0-10")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R60 S60", "0-60 60-160")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 170 S100 | 180 R60", "0-60 100-160")]
    public async Task ALateResumeEvent_CutsASuspensionThatStatusesEnded_AndNoStatusSuspendsThatTimeAgain(string arrivals, string expected) =>
        Text(Suspending(await SpansOfAsync(arrivals))).Should().Be(expected);

    /// <summary>
    /// What the statuses report after the resume event and a delivering status is a suspension of its own, in any order of
    /// arrival, and so is one that a suspend event reports. It ends where the records end it.
    /// </summary>
    [Theory]
    [InlineData("1 s0 | 11 s10 | 21 R20 | 46 s45 | 71 r70 | 80 S40", "0-20 40-70")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R60 | 190 S100", "0-60 100-160")]
    [InlineData("1 s0 | 151 s150 | 161 r160 | 180 R60 | 190 S100 | 200 R130", "0-60 100-130")]
    [InlineData("46 s45 | 47 S40 | 61 R60 | 71 r70 | 72 s0 | 80 R20", "0-20 40-60")]
    [InlineData("1 s0 | 61 R60 | 101 s100 | 161 r160 | 170 r70", "0-60 100-160")]
    [InlineData("1 s0 | 101 s100 | 161 r160 | 170 R60 | 180 r70", "0-60 100-160")]
    [InlineData("101 s100 | 161 r160 | 170 R60 | 180 s0 | 190 r70", "0-60 100-160")]
    [InlineData("101 s100 | 161 r160 | 170 R60 | 180 r70 | 190 s0", "0-60 100-160")]
    [InlineData("1 r-5 | 2 S0 | 21 r20 | 101 s100 | 161 r160 | 180 R60", "0-60 100-160")]
    [InlineData("1 s0 | 6 s5 | 8 R7 | 31 r30 | 41 s40 | 46 s45 | 71 r70", "0-7 40-70")]
    public async Task ASuspensionAfterAResumeEvent_IsOneOfItsOwn(string arrivals, string expected) =>
        Text(Joined(Suspending(await SpansOfAsync(arrivals)))).Should().Be(expected);

    /// <summary>A delivering status long after the run does not say when the pump resumed.</summary>
    [Fact]
    public async Task ASuspendAfterAResumeEvent_EndsNoLaterThanAnExpiry() =>
        Text(Suspending(await SpansOfAsync("1 s0 | 151 s150 | 5001 r5000 | 5002 R60 | 5003 S100"))).Should().Be("0-60 100-1540");

    /// <summary>A suspension that a resume of its own time ended suspends nothing when its status is sent again.</summary>
    [Fact]
    public async Task ASuspensionEndedAtItsOwnStart_StaysSo_WhenItsStatusIsSentAgain() =>
        Text(await SpansOfAsync("1 r-5 | 11 s10 | 12 R10 | 21 r20 | 22 s10")).Should().Be("10-10");

    /// <summary>With no delivering status between, a suspended status after the resume event reports nothing new.</summary>
    [Fact]
    public async Task ASuspensionAfterAResumeEvent_WithNoDeliveringStatusBetween_IsNotSeen() =>
        Text(Suspending(await SpansOfAsync("1 s0 | 6 s5 | 8 R7 | 41 s40 | 46 s45 | 71 r70"))).Should().Be("0-7");

    /// <summary>A resume event that arrived before the statuses of a suspension were sent ended the one before it.</summary>
    [Theory]
    [InlineData("1 S0 | 31 R30 | 33 r32@17 | 41 s40@25 | 101 r100@85", "0-30 40-85")]
    [InlineData("200 S0 | 201 R30 | 202 r32@17 | 203 s40@25 | 204 r100@85", "0-30 40-85")]
    [InlineData("1 S0 | 60 R62 | 61 r60 | 62 s61 | 66 s65 | 101 r100", "0-62 65-100")]
    public async Task AResumeEventBeforeASuspension_DoesNotEndIt_WhenAClockIsWrong(string arrivals, string expected) =>
        Text(Suspending(await SpansOfAsync(arrivals))).Should().Be(expected);

    public static TheoryData<string, string> OrdersWithASecondSuspension
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var order in Permutations(["s0", "R60", "r70", "s100", "r160"]))
                data.Add(string.Join(' ', order), "0-60 100-160");
            return data;
        }
    }

    public static TheoryData<string> OrdersWithASecondSuspensionOfAnEvent =>
        [.. Permutations(["s0", "R20", "s45", "r70", "S40"]).Select(order => string.Join(' ', order)), "s45 r70 s0 R20,S40"];

    /// <summary>
    /// The suspend event ends with the statuses in every order. A status that arrives while it is open repeats it, so one
    /// before it can open none (<see cref="PumpSuspensionFold"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(OrdersWithASecondSuspensionOfAnEvent))]
    public async Task ASuspendEventAfterAResumeEvent_EndsWithTheStatusesInEveryOrder(string arrivals)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var (arrival, order) in arrivals.Split(' ').Select((a, i) => (a, i)))
            await pump.ArriveAsync(300 + (10 * order), arrival.Replace(',', ' '));

        var suspended = Text(Joined(Suspending(await pump.SuspensionsAsync())));
        if (arrivals.IndexOf("S40", StringComparison.Ordinal) > arrivals.IndexOf("s0", StringComparison.Ordinal))
            suspended.Should().Be("0-20 40-70");
        else
            suspended.Should().BeOneOf("0-20 40-70", "40-70");
    }

    [Theory]
    [MemberData(nameof(OrdersWithASecondSuspension))]
    public async Task ASecondSuspensionOfTheStatuses_StaysInEveryOrder(string arrivals, string expected)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var (arrival, order) in arrivals.Split(' ').Select((a, i) => (a, i)))
            await pump.ArriveAsync(300 + (10 * order), arrival.Replace(',', ' '));

        Text(Joined(Suspending(await pump.SuspensionsAsync()))).Should().Be(expected);
    }

    public static TheoryData<string> OrdersOfStatusesAndAResume =>
        [.. Permutations(["s0", "s50", "s100", "r120", "R60"]).Select(order => string.Join(' ', order))];

    /// <summary>The statuses and the resume give the same suspended time in every order, one by one and in one upload.</summary>
    [Theory]
    [MemberData(nameof(OrdersOfStatusesAndAResume))]
    public async Task StatusesAndAResumeEvent_InEveryOrder_SuspendTheTimeUpToTheResume(string arrivals)
    {
        using var pump = new Pump(Source.Treatments);

        await pump.ArriveLateAsync(arrivals.Split(' '));

        Text(Joined(Suspending(await pump.SuspensionsAsync()))).Should().Be("0-60");

        await pump.ArriveAsync(300, "s0 s50 s100 r120");

        Text(Joined(Suspending(await pump.SuspensionsAsync()))).Should().Be("0-60");
    }

    /// <summary>A delivering status that arrives late does not cut a suspension that a resume event ended.</summary>
    [Theory]
    [InlineData("1 S0 | 161 R160 | 180 s30 | 181 r60", "0-160")]
    [InlineData("1 S0 | 161 R160 | 180 s30 r60", "0-160")]
    [InlineData("1 s0 | 161 R160 | 180 r60", "0-160")]
    public async Task ALateDeliveringStatus_DoesNotCutASuspensionThatAResumeEventEnded(string arrivals, string expected) =>
        Text(Suspending(await SpansOfAsync(arrivals))).Should().Be(expected);

    /// <summary>A person's end stays, though a delivering status follows it.</summary>
    [Fact]
    public async Task ALateResumeEvent_InsideAStatusSuspensionAPersonEnded_LeavesItsEnd()
    {
        using var pump = new Pump(Source.Treatments);
        await pump.ArriveAsync(1, "s0");
        await pump.ArriveAsync(161, "r160");
        await pump.EndByHandAsync(null, at: 120);

        await pump.ArriveAsync(180, "R60");

        Text(await pump.SuspensionsAsync()).Should().Be("0-120");
    }

    /// <summary>Those of <paramref name="spans"/> that cover time.</summary>
    private static List<(int Start, int? End)> Suspending(IReadOnlyList<(int Start, int? End)> spans) =>
        [.. spans.Where(s => s.End != s.Start)];

    private static async Task<IReadOnlyList<(int Start, int? End)>> SpansOfAsync(string arrivals)
    {
        using var pump = new Pump(Source.Treatments);

        foreach (var arrival in arrivals.Split(" | "))
        {
            var events = arrival.IndexOf(' ');
            await pump.ArriveAsync(int.Parse(arrival[..events]), arrival[(events + 1)..]);
        }

        return await pump.SuspensionsAsync();
    }

    /// <summary>
    /// A late resume cuts a suspension that covered two stored suspends. The first opens the rest of it, and the
    /// second adds nothing to that.
    /// </summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task ALateResume_CuttingASuspensionThatCoveredTwoSuspends_KeepsTheTimeFromTheFirst(Source source)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync("S0", "R60", "S50", "S55", "R40");

        Text(await pump.SuspensionsAsync()).Should().Be("0-40 50-60");
    }

    /// <summary>
    /// A resume while two suspensions that started together are open, one of another writer, both ended in the store
    /// by one dated a day ahead: it ends the ahead one at its own start and both of the others at its own time, and
    /// leaves one a person ended. The records nearest the resume do not hold the suspend.
    /// </summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task AResume_EndsEveryOpenSuspension_AndOnlyThose(Source source)
    {
        const int dayAhead = 24 * 60;
        using var pump = new Pump(source);
        await pump.StoreOtherSuspensionAsync("ended-by-hand", arrived: -30, start: -30);
        await pump.EndByHandAsync("ended-by-hand", at: -10);
        await pump.ArriveAsync(0, "S0");
        await pump.StoreOtherSuspensionAsync("beside", arrived: 1, start: 0);
        await pump.StoreOtherSuspensionAsync("ahead", arrived: 5, start: dayAhead);
        if (source == Source.Statuses)
            await pump.ArriveAsync(20, "S20");

        await pump.ArriveAsync(30, "R30");

        Text(await pump.SuspensionsAsync()).Should().Be($"-30--10 0-30 0-30 {dayAhead}-{dayAhead}");
    }

    /// <summary>A late resume inside a suspension a person ended leaves that end.</summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task ALateResume_InsideASuspensionEndedByHand_LeavesItsEnd(Source source)
    {
        using var pump = new Pump(source);
        await pump.ArriveAsync(0, "S0");
        await pump.EndByHandAsync(null, at: 120);

        await pump.ArriveAsync(180, "R60");

        Text(await pump.SuspensionsAsync()).Should().Be("0-120");
    }

    private static TheoryData<Source, string, string> Orders((string[] Events, (int, int)[] Expected)[] histories)
    {
        var data = new TheoryData<Source, string, string>();
        foreach (var source in Enum.GetValues<Source>())
        {
            foreach (var (events, expected) in histories)
            {
                foreach (var order in Permutations(events))
                    data.Add(source, string.Join(' ', order), Text(expected));
            }
        }

        return data;
    }

    private static IEnumerable<string[]> Permutations(string[] events) =>
        events.Length <= 1
            ? [events]
            : events.SelectMany((first, i) =>
                Permutations([.. events.Where((_, other) => other != i)]).Select(rest => (string[])[first, .. rest]));

    /// <summary>Every split of <paramref name="events"/>, in their order, into uploads.</summary>
    private static IEnumerable<string> Splits(string[] events) =>
        events.Length == 1
            ? events
            : Splits(events[1..]).SelectMany(rest => (string[])[$"{events[0]} {rest}", $"{events[0]} | {rest}"]);

    private static string Text((int Start, int End)[] spans) =>
        Text([.. spans.Select(s => (s.Start, (int?)s.End))]);

    private static string Text(IReadOnlyList<(int Start, int? End)> spans) =>
        string.Join(' ', spans.Select(s => $"{s.Start}-{s.End?.ToString() ?? "open"}"));

    /// <summary>The time the spans cover, with spans that touch or overlap as one.</summary>
    private static List<(int Start, int? End)> Joined(IReadOnlyList<(int Start, int? End)> spans)
    {
        var joined = new List<(int Start, int? End)>();
        foreach (var span in spans)
        {
            if (joined.Count > 0 && joined[^1] is var last && (last.End is null || last.End >= span.Start))
                joined[^1] = (last.Start, last.End is null || span.End is null ? (int?)null : Math.Max(last.End.Value, span.End.Value));
            else
                joined.Add(span);
        }

        return joined;
    }

    /// <summary>
    /// One pump whose suspends (<c>S</c>) and resumes (<c>R</c>), each at a minute, one source reports. An event in lower
    /// case is a status whatever the source, with <c>@</c> the minute its pump clock showed.
    /// </summary>
    private sealed class Pump : IDisposable
    {
        private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        private readonly Source _source;
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
        private readonly SqliteTestDatabase _db;
        private readonly NocturneDbContext _context;
        private readonly AuditContext _audit = new();
        private readonly StateSpanRepository _spans;
        private readonly Func<IReadOnlyList<Treatment>, Task> _uploadTreatments;
        private readonly Func<IReadOnlyList<DeviceStatus>, Task> _uploadStatuses;

        public Pump(Source source)
        {
            _source = source;
            _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor()).WithClock(_clock);
            _context = _db.CreateContext();
            var contexts = new TestNocturneDbContextFactory(_context);
            var dedup = Mock.Of<IDuplicateLinker>();
            _spans = new StateSpanRepository(contexts, dedup, _audit, NullLogger<StateSpanRepository>.Instance);
            var service = new StateSpanService(_spans, NullLogger<StateSpanService>.Instance);
            _uploadTreatments = TreatmentDecomposerDoubles.StoredUploads(contexts, dedup, _audit, service, _clock);
            _uploadStatuses = DeviceStatusDecomposerDoubles.StoredUploads(contexts, _audit, service, _clock);
        }

        public void Dispose()
        {
            _context.Dispose();
            _db.Dispose();
        }

        /// <summary>Sends each upload, all after the last event of them happened.</summary>
        public async Task ArriveLateAsync(params string[] uploads)
        {
            foreach (var (upload, i) in uploads.Select((u, i) => (u, i)))
                await ArriveAsync(120 + (10 * i), upload);
        }

        /// <summary>Sends <paramref name="upload"/>, its events separated by spaces.</summary>
        public async Task ArriveAsync(int arrived, string upload)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrived)));
            var events = upload.Split(' ');
            var bySource = events.ToLookup(e => _source == Source.Treatments && char.IsUpper(e[0]) ? Source.Treatments : Source.Statuses);
            if (bySource.Contains(Source.Treatments))
                await _uploadTreatments([.. bySource[Source.Treatments].Select(TreatmentOf)]);
            if (bySource.Contains(Source.Statuses))
                await _uploadStatuses([.. bySource[Source.Statuses].Select(StatusOf)]);
        }

        private static Treatment TreatmentOf(string pumpEvent) => new()
        {
            Id = pumpEvent,
            EventType = IsSuspend(pumpEvent) ? "Pump Suspend" : "Pump Resume",
            Mills = MillsOf(pumpEvent),
        };

        private static DeviceStatus StatusOf(string pumpEvent) => new()
        {
            Id = pumpEvent,
            Mills = MillsOf(pumpEvent),
            Device = "openaps://test",
            Pump = new PumpStatus
            {
                Clock = pumpEvent.Split('@') is [_, var shown] ? T.AddMinutes(int.Parse(shown)).ToString("o") : null,
                Status = new PumpStatusDetails { Suspended = pumpEvent[0] == 'u' ? null : IsSuspend(pumpEvent) },
            },
        };

        private static bool IsSuspend(string pumpEvent) => char.ToUpperInvariant(pumpEvent[0]) == 'S';

        private static long MillsOf(string pumpEvent) =>
            new DateTimeOffset(T.AddMinutes(int.Parse(pumpEvent[1..].Split('@')[0]))).ToUnixTimeMilliseconds();

        /// <summary>Stores an open suspension as another writer does.</summary>
        public async Task StoreOtherSuspensionAsync(string id, int arrived, int start)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrived)));
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = PumpModeState.Suspended.ToString(),
                StartTimestamp = T.AddMinutes(start),
                Source = "other",
                OriginalId = id,
            }, WriteOrigin.Live);
        }

        /// <summary>Deletes the span of the treatment <paramref name="suspend"/>, as a person does.</summary>
        public async Task DeleteAsync(string suspend)
        {
            var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Single(s => s.OriginalId == PumpSuspensionSpanKeys.OfDeviceEvent(suspend));
            _context.ActingAs(_audit);
            (await _spans.DeleteStateSpanAsync(span.Id!, WriteOrigin.Live)).Should().ContainSingle();
        }

        /// <summary>Sends the treatment <paramref name="pumpEvent"/> again, dated at <paramref name="at"/>.</summary>
        public async Task EditAsync(int arrived, string pumpEvent, int at)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrived)));
            var edited = TreatmentOf(pumpEvent);
            edited.Mills = new DateTimeOffset(T.AddMinutes(at)).ToUnixTimeMilliseconds();
            await _uploadTreatments([edited]);
        }

        /// <summary>Sets the start of the span of the treatment <paramref name="suspend"/>, as a person does.</summary>
        public async Task StartByHandAsync(string suspend, int at)
        {
            var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Single(s => s.OriginalId == PumpSuspensionSpanKeys.OfDeviceEvent(suspend));
            span.StartTimestamp = T.AddMinutes(at);
            (await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
        }

        /// <summary>Ends the suspension <paramref name="id"/>, or the only one, as a person does.</summary>
        public async Task EndByHandAsync(string? id, int at)
        {
            var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Single(s => id is null || s.OriginalId == id);
            span.EndTimestamp = T.AddMinutes(at);
            (await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
        }

        public async Task<IReadOnlyList<(int Start, int? End)>> SuspensionsAsync() =>
            [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
                .Select(s => (Minute(s.StartTimestamp), s.EndTimestamp is { } end ? Minute(end) : (int?)null))
                .Order()];

        private static int Minute(DateTime at) => (int)(at - T).TotalMinutes;
    }
}
