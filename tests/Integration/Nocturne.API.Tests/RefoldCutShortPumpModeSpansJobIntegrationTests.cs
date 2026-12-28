using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>refold-cut-short-pump-mode-spans</c> job against Postgres, run as the scheduler runs it. A real
/// suspension S1 the store ended at the start of a suspension A dated ahead, with its resume R1 stored but
/// never applied, is the shape a fold left before a span ending at its own start ended nothing. The records
/// are stored through the real folds, their arrivals and the spans are then set to a shape stored then, and
/// the job rebuilds the suspensions from S1 to the run out of the records alone.
/// </summary>
[Collection(ApiIntegrationShards.Ten)]
[Trait("Category", "Integration")]
public class RefoldCutShortPumpModeSpansJobIntegrationTests : PumpModeRefoldIntegrationTestBase
{
    private const string JobName = RefoldCutShortPumpModeSpansJob.JobName;
    private const string Suspended = nameof(PumpModeState.Suspended);

    private readonly DateTime _now = AtMillisecond(DateTime.UtcNow);

    public RefoldCutShortPumpModeSpansJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private DateTime Suspend => _now.AddMinutes(-4);
    private DateTime Resume => _now.AddMinutes(-3);
    private DateTime Ahead => _now.AddDays(1);
    private DateTime UserSuspended => _now.AddMinutes(-2);
    private DateTime UserEnded => _now.AddMinutes(-1);

    private DateTime T0 => _now.AddDays(-3);
    private DateTime R1 => T0.AddMinutes(1);
    private DateTime TA => T0.AddDays(1);
    private DateTime AArrived => T0.AddSeconds(30);
    private DateTime T3 => T0.AddDays(2);
    private DateTime R3 => T3.AddMinutes(1);

    /// <summary>How the suspensions after S1 were stored before the rebuild.</summary>
    public enum Stored
    {
        /// <summary>A ended at its own start when R1 overtook it, and S3 has its own span.</summary>
        AheadEndingAtItsStart,

        /// <summary>A ended by the store at S3, which has its own span.</summary>
        AheadEndedByTheNextSuspension,

        /// <summary>A open when S3 arrived, so S3 opened nothing, and R3 ended A.</summary>
        AheadAbsorbingTheNextSuspension,
    }

    [Theory]
    [InlineData(Stored.AheadEndingAtItsStart)]
    [InlineData(Stored.AheadEndedByTheNextSuspension)]
    [InlineData(Stored.AheadAbsorbingTheNextSuspension)]
    public async Task A_cut_short_suspension_ends_at_its_resume_and_the_next_one_has_its_own_span(Stored stored)
    {
        var tenant = await HistoryAsync(stored);

        await RunJobAsync(tenant);

        await AssertRebuiltAsync(tenant);
    }

    [Theory]
    [InlineData(Stored.AheadEndingAtItsStart)]
    [InlineData(Stored.AheadEndedByTheNextSuspension)]
    [InlineData(Stored.AheadAbsorbingTheNextSuspension)]
    public async Task A_second_run_changes_nothing(Stored stored)
    {
        var tenant = await HistoryAsync(stored);
        await RunJobAsync(tenant);
        var rebuilt = await AllSpansAsync(tenant);

        await RunJobAsync(tenant);

        (await AllSpansAsync(tenant)).Should().Equal(rebuilt);
    }

    /// <summary>
    /// Nothing is left cut short after a rebuild, so the second rebuild is made from the window the first
    /// one found: it rebuilds the spans the first one did.
    /// </summary>
    [Theory]
    [InlineData(Stored.AheadEndingAtItsStart)]
    [InlineData(Stored.AheadEndedByTheNextSuspension)]
    [InlineData(Stored.AheadAbsorbingTheNextSuspension)]
    public async Task A_second_rebuild_of_the_window_rebuilds_the_same_spans(Stored stored)
    {
        var tenant = await HistoryAsync(stored);
        var (_, window) = await RunJobAsync(tenant);
        var rebuilt = await AllSpansAsync(tenant);

        await RunJobAsync(tenant, cursor: window);

        var again = await AllSpansAsync(tenant);
        again.Select(Rebuilt).Should().Equal(rebuilt.Select(Rebuilt));
        again.Where(s => !IsSuspension(s)).Should().Equal(rebuilt.Where(s => !IsSuspension(s)), "a rebuild writes only suspensions");
        await AssertRebuiltAsync(tenant);
    }

    /// <summary>A note the user put on a rebuilt suspension is on its new row.</summary>
    [Fact]
    public async Task A_note_on_a_rebuilt_suspension_survives_the_job()
    {
        var tenant = await HistoryAsync(Stored.AheadEndedByTheNextSuspension);
        await NoteAsync(tenant, T3);

        await RunJobAsync(tenant);

        await AssertRebuiltAsync(tenant);
        (await NoteOfAsync(tenant, T3)).Should().Be("site change");
    }

    /// <summary>
    /// A suspension with no stored resume that the user ended stays ended where the user ended it, so the
    /// rebuild leaves no suspension open.
    /// </summary>
    [Fact]
    public async Task A_suspension_with_no_stored_resume_that_the_user_ended_stays_ended()
    {
        var tenant = await UserEndedAsync();

        await RunJobAsync(tenant);

        await AssertUserEditsKeptAsync(tenant);
    }

    /// <summary>
    /// A run that fails after the reset is retried without a second reset, which would delete the rows the
    /// failed run wrote and leave them as the latest rows deleted: the user's end and note are kept.
    /// </summary>
    [Theory]
    [InlineData(nameof(IStateSpanRepository.CarryPumpModeSpansAsync), 3)]
    [InlineData(nameof(IStateSpanRepository.KeepPumpModeSpanEndsAsync), 1)]
    public async Task A_rebuild_that_fails_once_keeps_the_users_end_and_note(string failing, int call)
    {
        var tenant = await UserEndedAsync();
        var calls = 0;

        var (resets, failedFrom) = await RunJobFailingOnceAsync(tenant, method => method.Name == failing && ++calls == call);

        resets.Should().Be(1);
        failedFrom!.At.Should().NotBeNull("the run that failed folded after the reset");
        await AssertUserEditsKeptAsync(tenant);
    }

    /// <summary>
    /// S1 cut short by the ahead span, which ended at its own start, and S3 with no stored resume, which the
    /// user ended and put a note on.
    /// </summary>
    private async Task<TenantContext> UserEndedAsync()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false));
        await ShapeAsync(tenant, Ahead, end: Ahead);
        await StoreStatusesAsync(tenant, Status("s3", UserSuspended, suspended: true));
        (await SuspensionsAsync(tenant))[UserSuspended].End.Should().BeNull("nothing resumed it");
        await ShapeAsync(tenant, UserSuspended, end: UserEnded);
        await NoteAsync(tenant, UserSuspended);
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: true);
        return tenant;
    }

    private async Task AssertUserEditsKeptAsync(TenantContext tenant)
    {
        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Resume);
        spans[UserSuspended].End.Should().Be(UserEnded);
        spans.Values.Should().NotContain(s => s.End == null, "the pump does not read as suspended now");
        (await NoteOfAsync(tenant, UserSuspended)).Should().Be("site change");
    }

    /// <summary>
    /// The pump's mode spans are folded from the same statuses as its suspensions, and the rebuild leaves
    /// them as they are.
    /// </summary>
    [Fact]
    public async Task A_mode_change_in_the_window_keeps_its_spans()
    {
        var tenant = await HistoryAsync(Stored.AheadEndedByTheNextSuspension);
        await StoreStatusesAsync(tenant, Status("m1", T0.AddHours(2), suspended: false, mode: nameof(PumpModeState.Manual)));
        await StoreStatusesAsync(tenant, Status("m2", T0.AddHours(3), suspended: false, mode: nameof(PumpModeState.Automatic)));
        var modes = (await AllSpansAsync(tenant)).Where(s => s.Category == "PumpMode" && !IsSuspension(s)).ToList();
        modes.Select(s => s.State).Should().Contain([nameof(PumpModeState.Manual), nameof(PumpModeState.Automatic)]);

        await RunJobAsync(tenant);

        await AssertRebuiltAsync(tenant);
        (await AllSpansAsync(tenant)).Where(s => s.Category == "PumpMode" && !IsSuspension(s)).Should().Equal(modes);
    }

    /// <summary>
    /// The spans the rebuild deletes are deleted by the system, so each comes back under its key, and no live
    /// span names a deleted one as what ended it.
    /// </summary>
    [Fact]
    public async Task The_rebuilt_spans_come_back_under_their_keys_and_nothing_points_at_a_deleted_one()
    {
        var tenant = await HistoryAsync(Stored.AheadEndedByTheNextSuspension);
        var keys = (await SuspensionsAsync(tenant)).Values.Select(s => s.Key).ToList();

        await RunJobAsync(tenant);

        (await SuspensionsAsync(tenant)).Values.Select(s => s.Key).Should().Equal(keys);
        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<long>(
            """
            SELECT count(*) FROM state_spans
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NOT NULL AND NOT deleted_by_user
            """,
            ("tenant", tenant.TenantId))).Should().Be(3, "the rebuild deleted each of the three");
        (await conn.ScalarAsync<long>(
            """
            SELECT count(*) FROM state_spans
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NOT NULL AND deleted_by_user
            """,
            ("tenant", tenant.TenantId))).Should().Be(0);
        (await conn.ScalarAsync<long>(
            """
            SELECT count(*) FROM state_spans s JOIN state_spans d ON d.id = s.superseded_by_id
            WHERE s.tenant_id = @tenant AND s.deleted_at IS NULL AND d.deleted_at IS NOT NULL
            """,
            ("tenant", tenant.TenantId))).Should().Be(0);
    }

    [Fact]
    public async Task A_connectors_suspend_with_no_id_and_a_mirrored_one_in_the_window_open_no_span()
    {
        var tenant = await HistoryAsync(Stored.AheadEndingAtItsStart);
        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:connector"))
        {
            var events = scope.ServiceProvider.GetRequiredService<IDeviceEventRepository>();
            await events.CreateAsync(
                ConnectorEvent(DeviceEventType.PumpSuspend, T0.AddMinutes(10), legacyId: null), WriteOrigin.Backfill);
            await events.CreateAsync(
                ConnectorEvent(DeviceEventType.PumpSuspend, T0.AddMinutes(20), legacyId: "mirrored", DataSources.NocturneRemoteConnector),
                WriteOrigin.Backfill);
        }

        await RunJobAsync(tenant);

        await AssertRebuiltAsync(tenant);
        (await AllSpansAsync(tenant)).Should().NotContain(s => s.Key == PumpSuspensionSpanKeys.DeviceEventPrefix)
            .And.NotContain(s => s.Key == PumpSuspensionSpanKeys.OfDeviceEvent("mirrored"));
    }

    /// <summary>
    /// With no resume stored for S1 the fold opens S1, and the store ends it where A, open, starts: the
    /// suspension then runs on from A, as nothing resumed it.
    /// </summary>
    [Fact]
    public async Task With_no_stored_resume_the_suspension_ends_where_the_store_ends_it_at_the_one_ahead()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", T0, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", TA));
        await ArriveAsync(tenant, "s1", T0);
        await ArriveAsync(tenant, "ahead", AArrived);
        await ShapeAsync(tenant, TA, end: null, createdAt: AArrived);
        await ShapeAsync(tenant, T0, end: TA, supersededBy: TA);

        await RunJobAsync(tenant);
        var rebuilt = await SuspensionsAsync(tenant);
        await RunJobAsync(tenant);

        rebuilt.Keys.Should().Equal(T0, TA);
        rebuilt[T0].End.Should().Be(TA);
        rebuilt[T0].SupersededBy.Should().Be(rebuilt[TA].Id);
        rebuilt[TA].End.Should().BeNull();
        (await SuspensionsAsync(tenant)).Values.Select(Content).Should().Equal(rebuilt.Values.Select(Content),
            "the pair is still cut short, so the second run rebuilds the same spans");
    }

    [Fact]
    public async Task Pages_of_records_rebuild_what_one_run_does()
    {
        var tenant = await HistoryAsync(Stored.AheadAbsorbingTheNextSuspension);

        var (runs, _) = await RunJobAsync(tenant, inputsPerRun: 2);

        runs.Should().Be(5, "one run finds the window, one resets it, and three fold two, two and one of its five records");
        await AssertRebuiltAsync(tenant);
    }

    [Fact]
    public async Task A_run_that_throws_part_way_is_retried_from_its_cursor_without_a_second_reset()
    {
        var tenant = await HistoryAsync(Stored.AheadEndingAtItsStart);
        var carries = 0;

        var (resets, failedFrom) = await RunJobFailingOnceAsync(
            tenant, method => method.Name == nameof(IStateSpanRepository.CarryPumpModeSpansAsync) && ++carries == 1,
            inputsPerRun: 2);

        resets.Should().Be(1);
        failedFrom!.At.Should().Be(RefoldCutShortPumpModeSpansJob.ResetDone, "the run that failed folded the first page");
        await AssertRebuiltAsync(tenant);
    }

    [Fact]
    public async Task A_stored_status_resume_ends_the_real_suspension_and_no_other_category_changes()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead), Override("override", Suspend));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: false);
        var otherCategories = await OtherCategoriesAsync(tenant);
        otherCategories.Should().NotBeEmpty();

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Resume);
        spans[Suspend].SupersededBy.Should().BeNull();
        spans[Ahead].End.Should().Be(Ahead, "the span dated ahead ends at its own start");
        spans.Should().HaveCount(2);
        (await OtherCategoriesAsync(tenant)).Should().Equal(otherCategories);
    }

    [Fact]
    public async Task A_stored_treatment_resume_ends_the_real_suspension()
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("suspend", "Pump Suspend", Suspend));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", Resume));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: false);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Resume);
        spans[Suspend].SupersededBy.Should().BeNull();
        spans[Ahead].End.Should().Be(Ahead);
        spans.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_real_suspension_held_by_a_span_ending_at_its_own_start_ends_at_its_resume()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: true);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Resume);
        spans[Suspend].SupersededBy.Should().BeNull();
        spans[Ahead].End.Should().Be(Ahead);
    }

    /// <summary>
    /// The window runs past the resume to a later suspension and its resume, which are folded again: the
    /// later span comes back under its key with its own start and end.
    /// </summary>
    [Fact]
    public async Task The_suspension_after_the_resume_keeps_its_span()
    {
        var tenant = await NewTenantAsync();
        var (next, nextResume) = (_now.AddMinutes(-2), _now.AddMinutes(-1));
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreStatusesAsync(tenant,
            Status("s2", Resume, suspended: false), Status("s3", next, suspended: true), Status("s4", nextResume, suspended: false));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: false);
        var before = await SuspensionsAsync(tenant);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Resume);
        Content(spans[next]).Should().Be(Content(before[next]));
        spans[next].End.Should().Be(nextResume);
        spans.Should().HaveCount(3);
    }

    /// <summary>
    /// A source whose clock is behind the pump's dates each status before the pump's time for it, so the
    /// resume is dated before the real span starts; the window starts where the source dated the status
    /// that opened the span.
    /// </summary>
    [Fact]
    public async Task A_resume_from_a_source_clock_behind_the_pump_ends_the_real_suspension()
    {
        var tenant = await NewTenantAsync();
        var behind = TimeSpan.FromMinutes(10);
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true, sent: Suspend - behind));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false, sent: Resume - behind));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: false);

        await RunJobAsync(tenant);

        (await SuspensionsAsync(tenant))[Suspend].End.Should().Be(Resume);
    }

    /// <summary>
    /// With the source's clock behind the pump's, a suspension that started before the window and ended in
    /// it was resumed by a status dated before the window too: the window moves back to the status that
    /// opened it, so its resume is folded again and it ends there.
    /// </summary>
    [Fact]
    public async Task A_suspension_reaching_into_the_window_from_a_source_clock_behind_ends_at_its_resume()
    {
        var tenant = await NewTenantAsync();
        var behind = TimeSpan.FromMinutes(10);
        var (before, beforeResume) = (Suspend.AddMinutes(-20), Suspend.AddMinutes(-5));
        await StoreStatusesAsync(tenant, Status("s0", before, suspended: true, sent: before - behind));
        await StoreStatusesAsync(tenant, Status("r0", beforeResume, suspended: false, sent: beforeResume - behind));
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true, sent: Suspend - behind));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false, sent: Resume - behind));
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: false);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[before].End.Should().Be(beforeResume);
        spans[Suspend].End.Should().Be(Resume);
        spans.Values.Where(s => s.Start <= _now).Should().NotContain(s => s.End == null);
    }

    /// <summary>
    /// The resume that ended the ahead span at its own start is gone, so the folds of what is stored leave
    /// the ahead span open, and the real one ended at it. Both rows replaced were ended, so neither is left
    /// open: the ahead one keeps its end, at its own start, which ends nothing, and the real one keeps the
    /// end it had there.
    /// </summary>
    [Fact]
    public async Task With_its_resume_deleted_a_span_held_by_one_ending_at_its_own_start_keeps_its_end()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        await StoreTreatmentsAsync(tenant, PumpEvent("resume", "Pump Resume", Resume));
        await DeleteDeviceEventAsync(tenant, "resume");
        await CutShortAsync(tenant, Suspend, aheadEndsNothing: true);

        await RunJobAsync(tenant);

        var spans = await SuspensionsAsync(tenant);
        spans[Suspend].End.Should().Be(Ahead);
        spans[Suspend].SupersededBy.Should().BeNull();
        spans[Ahead].End.Should().Be(Ahead);
    }

    [Fact]
    public async Task With_no_stored_resume_a_span_cut_short_by_an_open_span_ahead_is_left_as_the_fold_leaves_it()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", Ahead));
        var before = await SuspensionsAsync(tenant);
        before[Suspend].End.Should().Be(Ahead, "the store ends it at the open span ahead of it");

        await RunJobAsync(tenant);

        (await SuspensionsAsync(tenant)).Values.Select(Content).Should().Equal(before.Values.Select(Content));
    }

    [Fact]
    public async Task Folding_the_records_of_a_window_its_folds_already_ran_over_again_changes_nothing()
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", Suspend, suspended: true));
        await StoreStatusesAsync(tenant, Status("s2", Resume, suspended: false));
        await StoreTreatmentsAsync(tenant,
            PumpEvent("suspend", "Pump Suspend", _now.AddMinutes(-2)), PumpEvent("resume", "Pump Resume", _now.AddMinutes(-1)));
        var before = await AllSpansAsync(tenant);
        before.Should().HaveCount(2);

        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName)))
        {
            var statuses = scope.ServiceProvider.GetRequiredService<IDeviceStatusService>();
            var treatments = scope.ServiceProvider.GetRequiredService<ITreatmentService>();
            var from = Suspend.AddMinutes(-5);
            await statuses.ReplayPumpModesAsync(
                [.. (await statuses.GetPumpSuspensionInputsAsync(from, null, int.MaxValue)).Select(i => i.Id)], WriteOrigin.Live);
            await treatments.ReplayPumpSuspensionsAsync(
                [.. (await treatments.GetPumpSuspensionInputsAsync(from, null, int.MaxValue)).Select(i => i.Id)], WriteOrigin.Live);
        }

        (await AllSpansAsync(tenant)).Should().Equal(before);
    }

    /// <summary>
    /// Statuses stored one at a time, some dated before statuses stored earlier. The rebuild folds each upload
    /// again as it arrived, with the stored status after a late one folded against it and read as stored by
    /// then, so it rebuilds the spans the live folds stored.
    /// </summary>
    /// <remarks>
    /// In <c>successor-stored-after-a-later-late-status</c> the status read first after <c>resume-late</c> when
    /// it is folded again is <c>suspend-late</c>, stored after it, and the one stored by then is <c>still</c>.
    /// </remarks>
    [Theory]
    [InlineData("late-resume-and-suspend")]
    [InlineData("suspend-before-late-resume")]
    [InlineData("suspend-between-late-resume-and-resume")]
    [InlineData("still-between-late-resume-and-resume")]
    [InlineData("successor-stored-after-a-later-late-status")]
    [InlineData("late-resume-with-a-later-suspension-open")]
    [InlineData("late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open")]
    public async Task A_rebuild_of_statuses_stored_out_of_order_rebuilds_the_spans_their_folds_stored(string sequence)
    {
        var tenant = await NewTenantAsync();
        var t = _now.AddHours(-2);
        (string Id, int Minutes, bool Suspended)[] arrivals = sequence switch
        {
            "late-resume-and-suspend" =>
                [("before", -60, false), ("suspend", 0, true), ("still", 15, true), ("resume", 30, false),
                    ("resume-late", 18, false), ("suspend-late", 20, true)],
            "suspend-before-late-resume" =>
                [("before", -60, false), ("suspend", 0, true), ("suspend-again", 45, true), ("resume-late", 30, false),
                    ("still", 60, true), ("resume", 90, false)],
            "suspend-between-late-resume-and-resume" =>
                [("before", -60, false), ("suspend", 0, true), ("suspend-again", 45, true), ("still", 60, true),
                    ("resume", 90, false), ("resume-late", 30, false)],
            "still-between-late-resume-and-resume" =>
                [("before", -60, false), ("suspend", 0, true), ("still", 15, true), ("still-again", 25, true),
                    ("resume", 30, false), ("resume-late", 18, false)],
            "late-resume-with-a-later-suspension-open" =>
                [("before", -60, false), ("suspend", 0, true), ("still", 60, true), ("resume", 90, false),
                    ("suspend-new", 100, true), ("resume-late", 30, false)],
            "late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open" =>
                [("before", -60, false), ("suspend", 50, true), ("resume", 90, false), ("suspend-new", 100, true),
                    ("suspend-late", 20, true)],
            _ =>
                [("before", -60, false), ("suspend", 0, true), ("still", 30, true), ("resume-late", 10, false),
                    ("suspend-late", 20, true)],
        };
        List<(DateTime, DateTime?)> expected = sequence switch
        {
            "late-resume-and-suspend" => [(t, t.AddMinutes(18)), (t.AddMinutes(20), t.AddMinutes(30))],
            "still-between-late-resume-and-resume" => [(t, t.AddMinutes(18)), (t.AddMinutes(25), t.AddMinutes(30))],
            "successor-stored-after-a-later-late-status" =>
                [(t, t.AddMinutes(10)), (t.AddMinutes(20), t.AddMinutes(30)), (t.AddMinutes(30), null)],
            "late-resume-with-a-later-suspension-open" =>
                [(t, t.AddMinutes(30)), (t.AddMinutes(60), t.AddMinutes(90)), (t.AddMinutes(100), null)],
            "late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open" =>
                [(t.AddMinutes(20), t.AddMinutes(50)), (t.AddMinutes(50), t.AddMinutes(90)), (t.AddMinutes(100), null)],
            _ => [(t, t.AddMinutes(30)), (t.AddMinutes(45), t.AddMinutes(90))],
        };
        foreach (var (id, minutes, suspended) in arrivals)
            await StoreStatusesAsync(tenant, Status(id, t.AddMinutes(minutes), suspended));

        var folded = await SuspensionsAsync(tenant);
        folded.Values.Select(s => (s.Start, s.End)).Should().Equal(expected);

        await RebuildFromAsync(tenant, t.AddMinutes(-90));

        (await SuspensionsAsync(tenant)).Values.Select(Content).Should().Equal(folded.Values.Select(Content));
    }

    /// <summary>
    /// Statuses that arrive after a suspension expired, each its hour and whether it says suspended, stored one by one or
    /// the late ones, after the bar, in one upload. The rebuild gives the spans the live folds stored.
    /// </summary>
    [Theory]
    [InlineData("S0 U10 U25 | S1 S11 S20 S26", "0-10 11-open")]
    [InlineData("S0 U10 U25 S1 S11 S20 S26 |", "0-10 11-open")]
    [InlineData("S0 U10 U25 S26 S11 D30 |", "0-10 11-26 26-26.25")]
    [InlineData("S0 U10 U25 S23 D22 D12 |", "0-10 23-open")]
    [InlineData("S0 S5 S10 S15 S20 U45 | D1", "0-1 5-24")]
    public async Task A_rebuild_of_statuses_that_arrived_after_a_suspension_expired_rebuilds_the_spans_their_folds_stored(
        string arrivals, string expected)
    {
        var tenant = await NewTenantAsync();
        var t = _now.AddHours(-60);
        DeviceStatus[] StatusesOf(string part) =>
        [
            .. part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => Status(
                s.ToLowerInvariant(), t.AddHours(int.Parse(s[1..])), s[0] switch { 'S' => true, 'D' => false, _ => null })),
        ];
        var parts = arrivals.Split('|');
        foreach (var status in StatusesOf(parts[0]))
            await StoreStatusesAsync(tenant, status);
        if (StatusesOf(parts[1]) is { Length: > 0 } late)
            await StoreStatusesAsync(tenant, late);

        var folded = await SuspensionsAsync(tenant);
        string.Join(' ', folded.Values.Select(s => $"{(s.Start - t).TotalHours}-{(s.End is { } end ? $"{(end - t).TotalHours}" : "open")}"))
            .Should().Be(expected);

        await RebuildFromAsync(tenant, t.AddMinutes(-90));

        (await SuspensionsAsync(tenant)).Values.Select(Content).Should().Equal(folded.Values.Select(Content));
    }

    /// <summary>
    /// Suspend and resume treatments stored in uploads, some dated before events stored earlier. The rebuild
    /// folds each upload again as it arrived, with the stored event after a late one folded again and read as
    /// stored by then, so it rebuilds the spans the live folds stored.
    /// </summary>
    [Theory]
    [InlineData("late-suspend-before-a-stored-resume")]
    [InlineData("late-suspend-uploaded-with-a-later-suspension")]
    [InlineData("late-resume-inside-a-suspension-a-later-resume-ended")]
    [InlineData("late-suspend-inside-the-cut-of-a-late-resume")]
    [InlineData("late-suspend-before-a-stored-resume-with-a-suspension-open-after-it")]
    [InlineData("late-resume-before-a-suspend-the-suspension-covered")]
    [InlineData("late-suspend-and-resume-at-one-instant")]
    public async Task A_rebuild_of_pump_events_stored_out_of_order_rebuilds_the_spans_their_folds_stored(string sequence)
    {
        var tenant = await NewTenantAsync();
        var t = _now.AddHours(-4);
        Treatment Suspend(string id, int minutes) => PumpEvent(id, "Pump Suspend", t.AddMinutes(minutes));
        Treatment Resume(string id, int minutes) => PumpEvent(id, "Pump Resume", t.AddMinutes(minutes));
        Treatment[][] uploads = sequence switch
        {
            "late-suspend-before-a-stored-resume" => [[Resume("resume", 60)], [Suspend("suspend", 0)]],
            "late-suspend-uploaded-with-a-later-suspension" =>
                [[Resume("resume", 60)], [Suspend("suspend", 0), Suspend("later", 120), Resume("later-resume", 180)]],
            "late-resume-inside-a-suspension-a-later-resume-ended" =>
                [[Suspend("suspend", 0)], [Resume("resume", 120)], [Resume("resume-late", 60)]],
            "late-suspend-before-a-stored-resume-with-a-suspension-open-after-it" =>
                [[Resume("resume", 60)], [Suspend("next", 120)], [Suspend("suspend", 0)]],
            "late-resume-before-a-suspend-the-suspension-covered" =>
                [[Suspend("suspend", 0)], [Resume("resume", 120)], [Suspend("suspend-again", 90)], [Resume("resume-late", 60)]],
            "late-suspend-and-resume-at-one-instant" =>
                [[Suspend("suspend", 0)], [Resume("resume", 120)], [Suspend("suspend-late", 60), Resume("resume-late", 60)]],
            _ =>
                [[Suspend("suspend", 0)], [Resume("resume", 120)], [Resume("resume-late", 60)],
                    [Suspend("suspend-late", 90)]],
        };
        List<(DateTime, DateTime?)> expected = sequence switch
        {
            "late-suspend-uploaded-with-a-later-suspension" => [(t, t.AddMinutes(60)), (t.AddMinutes(120), t.AddMinutes(180))],
            "late-suspend-inside-the-cut-of-a-late-resume" or "late-resume-before-a-suspend-the-suspension-covered" =>
                [(t, t.AddMinutes(60)), (t.AddMinutes(90), t.AddMinutes(120))],
            "late-suspend-and-resume-at-one-instant" => [(t, t.AddMinutes(60)), (t.AddMinutes(60), t.AddMinutes(120))],
            "late-suspend-before-a-stored-resume-with-a-suspension-open-after-it" =>
                [(t, t.AddMinutes(60)), (t.AddMinutes(120), null)],
            _ => [(t, t.AddMinutes(60))],
        };
        foreach (var upload in uploads)
            await StoreTreatmentsAsync(tenant, upload);

        var folded = await SuspensionsAsync(tenant);
        folded.Values.Select(s => (s.Start, s.End)).Should().Equal(expected);

        await RebuildFromAsync(tenant, t.AddMinutes(-90));

        (await SuspensionsAsync(tenant)).Values.Select(Content).Should().Equal(folded.Values.Select(Content));
    }

    /// <summary>
    /// A rebuild stopped once a transaction committed, and run again from its cursor, makes what one that runs
    /// through makes. The fourth upload folded, a late resume, ends one suspension and opens another, whose record
    /// arrived in an upload before it.
    /// </summary>
    /// <remarks>
    /// The second run finds: after the reset, no span and the rows it replaced; after a fold, the spans of the uploads
    /// folded so far with what they carry; after either carry, every span; after the ends are kept, a finished rebuild
    /// whose cursor is still that of the page.
    /// </remarks>
    [Theory]
    [InlineData(nameof(IStateSpanRepository.ResetPumpModeSpansAsync), 1, 2)]
    [InlineData(nameof(ITreatmentService.ReplayPumpSuspensionsAsync), 1, 1)]
    [InlineData(nameof(ITreatmentService.ReplayPumpSuspensionsAsync), 2, 1)]
    [InlineData(nameof(ITreatmentService.ReplayPumpSuspensionsAsync), 3, 1)]
    [InlineData(nameof(ITreatmentService.ReplayPumpSuspensionsAsync), 4, 1)]
    [InlineData(nameof(IStateSpanRepository.CarryPumpModeSpansAsync), 4, 1)]
    [InlineData(nameof(IStateSpanRepository.CarryPumpModeSpansFromAsync), 1, 1)]
    [InlineData(nameof(IStateSpanRepository.KeepPumpModeSpanEndsAsync), 1, 1)]
    public async Task A_rebuild_stopped_after_a_transaction_and_run_again_makes_what_one_run_makes(
        string step, int call, int expectedResets)
    {
        var (stopped, through) = (await CutHistoryAsync(), await CutHistoryAsync());
        await RunJobAsync(through, cursor: CutWindow);

        var resets = await StopAfterAsync(stopped, step, call);

        resets.Should().Be(expectedResets);
        var rebuilt = await CarriedAsync(stopped);
        rebuilt.Should().Equal(
            new CarriedRow(Cut0, Cut0.AddMinutes(60), Cut0.AddMinutes(1), null, null),
            new CarriedRow(Cut0.AddMinutes(90), Cut0.AddMinutes(120), Cut0.AddMinutes(122), "site change", "left"));
        rebuilt.Should().Equal(await CarriedAsync(through));
    }

    /// <summary>
    /// What a person changed on a rebuilt span between two runs, and what they removed from it, stay as they left them.
    /// The span at the start is still open when the run stops, so the second run opens it again over its stored row; the
    /// one at 90 minutes has its end.
    /// </summary>
    [Theory]
    [InlineData(0, 1, "metadata", "site change", "left")]
    [InlineData(0, 1, """(metadata - 'side') || '{"note": "changed"}'::jsonb""", "changed", null)]
    [InlineData(0, 1, "NULL", null, null)]
    [InlineData(90, 4, """(metadata - 'side') || '{"note": "changed"}'::jsonb""", "changed", null)]
    [InlineData(90, 4, "NULL", null, null)]
    public async Task What_a_person_left_on_a_span_between_two_runs_is_not_overwritten(
        int minutes, int foldsBeforeTheStop, string metadata, string? note, string? side)
    {
        var tenant = await CutHistoryAsync();
        var start = Cut0.AddMinutes(minutes);
        await SetMetadataAsync(tenant, start, NoteAndSide);

        await StopAfterAsync(
            tenant, nameof(ITreatmentService.ReplayPumpSuspensionsAsync), foldsBeforeTheStop,
            between: () => SetMetadataAsync(tenant, start, metadata));

        var span = (await CarriedAsync(tenant)).Single(s => s.Start == start);
        (span.Note, span.Side).Should().Be((note, side));
        span.CreatedAt.Should().Be(Cut0.AddMinutes(minutes == 0 ? 1 : 122));
    }

    /// <summary>
    /// A suspension with no stored resume, which a person ended and put a note on, is open until the last step of the
    /// rebuild. A run stopped before that step or after it leaves the end, the note and the arrival to the second run.
    /// </summary>
    [Theory]
    [InlineData(nameof(ITreatmentService.ReplayPumpSuspensionsAsync))]
    [InlineData(nameof(IStateSpanRepository.CarryPumpModeSpansFromAsync))]
    [InlineData(nameof(IStateSpanRepository.KeepPumpModeSpanEndsAsync))]
    public async Task A_treatment_suspension_a_person_ended_keeps_its_end_and_note_when_the_rebuild_stops(string step)
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("first", "Pump Suspend", Cut0));
        await ArriveAsync(tenant, "first", Cut0.AddMinutes(1));
        await ShapeAsync(tenant, Cut0, end: Cut0.AddMinutes(30));
        await SetMetadataAsync(tenant, Cut0, NoteAndSide);

        await StopAfterAsync(tenant, step, 1);

        (await CarriedAsync(tenant)).Should().Equal(
            new CarriedRow(Cut0, Cut0.AddMinutes(30), Cut0.AddMinutes(1), "site change", "left"));
    }

    /// <summary>
    /// A resume that arrives once the rebuild has passed the record of the covered suspend opens that suspend's span,
    /// which no upload still to fold names. The rebuild carries it before it keeps the ends. The resume at 60 minutes is
    /// folded after the one at 61, which had not arrived when it did, so it does not move the end that one gave.
    /// </summary>
    [Fact]
    public async Task A_span_an_upload_opens_for_a_record_already_folded_is_carried()
    {
        var tenant = await CutHistoryAsync();
        var folds = 0;

        var (_, failedFrom) = await RunJobFailingOnceAsync(
            tenant, method => method.Name == nameof(ITreatmentService.ReplayPumpSuspensionsAsync) && ++folds == 4,
            inputsPerRun: 1, from: CutWindow, between: async () =>
            {
                await StoreTreatmentsAsync(tenant, PumpEvent("between", "Pump Resume", Cut0.AddMinutes(61)));
                (await CarriedAsync(tenant)).Should().Contain(
                    s => s.Start == Cut0.AddMinutes(90) && s.Note == null, "the upload opened it without its note");
            });

        failedFrom!.At.Should().Be(new DateTimeOffset(Cut0.AddMinutes(122)), "the covered suspend is behind the cursor");
        (await CarriedAsync(tenant)).Should().Equal(
            new CarriedRow(Cut0, Cut0.AddMinutes(61), Cut0.AddMinutes(1), null, null),
            new CarriedRow(Cut0.AddMinutes(90), Cut0.AddMinutes(120), Cut0.AddMinutes(122), "site change", "left"));
    }

    /// <summary>
    /// A resume uploaded between two runs ends the span it falls in, and the second run keeps that end, with what the
    /// first one carried.
    /// </summary>
    [Fact]
    public async Task An_upload_between_two_runs_keeps_what_it_changed()
    {
        var tenant = await CutHistoryAsync();

        await StopAfterAsync(tenant, nameof(ITreatmentService.ReplayPumpSuspensionsAsync), 4,
            between: () => StoreTreatmentsAsync(tenant, PumpEvent("between", "Pump Resume", Cut0.AddMinutes(100))));

        (await CarriedAsync(tenant)).Should().Equal(
            new CarriedRow(Cut0, Cut0.AddMinutes(60), Cut0.AddMinutes(1), null, null),
            new CarriedRow(Cut0.AddMinutes(90), Cut0.AddMinutes(100), Cut0.AddMinutes(122), "site change", "left"));
    }

    /// <summary>
    /// The carry of a window finds the span of a record under each form its key takes: a snapshot's suspension and loop
    /// mode, and a treatment's under its id as it is, and under a uuid the event holds in upper case and the span in
    /// lower case, or the reverse. The span of a record dated before the window is left as it is.
    /// </summary>
    [Fact]
    public async Task The_carry_of_a_window_finds_a_span_under_every_form_of_its_key()
    {
        var tenant = await NewTenantAsync();
        var (upperEvent, upperSpan) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        DateTime At(int minutes) => Cut0.AddMinutes(minutes);
        await StoreStatusesAsync(tenant, Status("before", At(-60), suspended: true));
        await StoreStatusesAsync(tenant, Status("inside", At(0), suspended: true));
        var plain = PumpEvent("plain", "Pump Suspend", At(40));
        var plainId = plain.Id!;
        await StoreTreatmentsAsync(tenant, plain);
        await StoreTreatmentsAsync(tenant, PumpEvent("event", "Pump Suspend", At(60)));
        await StoreTreatmentsAsync(tenant, PumpEvent("span", "Pump Suspend", At(80)));
        await SetLegacyIdAsync("event", upperEvent.ToUpperInvariant());
        await SetLegacyIdAsync("span", upperSpan);

        List<Guid> snapshots;
        await using (var conn = await OpenPostgresAsync())
        {
            foreach (var table in new[] { "pump_snapshots", "device_events" })
            {
                await conn.ExecuteAsync(
                    $"UPDATE {table} SET sys_created_at = timestamp + interval '30 seconds' WHERE tenant_id = @tenant",
                    ("tenant", tenant.TenantId));
            }

            snapshots = await conn.QueryAsync(
                "SELECT id FROM pump_snapshots WHERE tenant_id = @tenant ORDER BY timestamp", r => r.GetGuid(0),
                ("tenant", tenant.TenantId));
            await conn.ExecuteAsync("DELETE FROM state_spans WHERE tenant_id = @tenant", ("tenant", tenant.TenantId));
        }

        snapshots.Should().HaveCount(2);
        (string Key, string State, int Minutes)[] spans =
        [
            (PumpSuspensionSpanKeys.OfStatus(snapshots[0]), Suspended, -60),
            (PumpSuspensionSpanKeys.OfStatus(snapshots[1]), Suspended, 0),
            (PumpModeSpanKeys.Of(snapshots[1]), nameof(PumpModeState.Manual), 20),
            (PumpSuspensionSpanKeys.OfDeviceEvent(plainId), Suspended, 40),
            (PumpSuspensionSpanKeys.OfDeviceEvent(upperEvent), Suspended, 60),
            (PumpSuspensionSpanKeys.OfDeviceEvent(upperSpan), Suspended, 80),
        ];
        await StoreSpansAsync();
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ExecuteAsync(
                $"UPDATE state_spans SET metadata = {NoteAndSide}, deleted_at = now() WHERE tenant_id = @tenant",
                ("tenant", tenant.TenantId))).Should().Be(spans.Length);
        }

        await StoreSpansAsync();
        await using (var conn = await OpenPostgresAsync())
        {
            (await conn.ExecuteAsync(
                "UPDATE state_spans SET original_id = @upper WHERE tenant_id = @tenant AND original_id = @key AND deleted_at IS NULL",
                ("tenant", tenant.TenantId), ("key", PumpSuspensionSpanKeys.OfDeviceEvent(upperSpan)),
                ("upper", PumpSuspensionSpanKeys.DeviceEventPrefix + upperSpan.ToUpperInvariant()))).Should().Be(1);
        }

        var outside = (await CarriedAsync(tenant))[0];
        outside.Note.Should().BeNull();

        await using (var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName)))
        {
            (await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>().CarryPumpModeSpansFromAsync(
                At(-30), WriteOrigin.Backfill, PumpFoldSpans.SuspensionsAndLoopModes)).Should().Be(5);
        }

        CarriedRow Carried(int minutes, int arrivedWith) => new(
            At(minutes), At(minutes + 1), At(arrivedWith).AddSeconds(30), "site change", "left");
        (await CarriedAsync(tenant)).Should().Equal(
            outside, Carried(0, 0), Carried(20, 0), Carried(40, 40), Carried(60, 60), Carried(80, 80));

        async Task SetLegacyIdAsync(string prefix, string legacyId)
        {
            await using var conn = await OpenPostgresAsync();
            (await conn.ExecuteAsync(
                "UPDATE device_events SET legacy_id = @id WHERE tenant_id = @tenant AND legacy_id LIKE @prefix",
                ("id", legacyId), ("tenant", tenant.TenantId), ("prefix", prefix + "%"))).Should().Be(1);
        }

        async Task StoreSpansAsync()
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
            await scope.ServiceProvider.GetRequiredService<IStateSpanRepository>().BulkUpsertAsync(
                spans.Select(s => new StateSpan
                {
                    Category = StateSpanCategory.PumpMode,
                    State = s.State,
                    StartTimestamp = At(s.Minutes),
                    EndTimestamp = At(s.Minutes + 1),
                    Source = "test",
                    OriginalId = s.Key,
                }), WriteOrigin.Backfill);
        }
    }

    private DateTime Cut0 => _now.AddHours(-4);

    private JobCursor CutWindow => new(Page: PumpModeSpanRefold.WholeMinutes(Cut0.AddMinutes(-90)));

    /// <summary>
    /// A suspension at <see cref="Cut0"/> that a resume at 120 minutes ended, a suspend at 90 minutes it covered, and a
    /// late resume at 60 minutes, which gave that suspend its own span. A person put a note and a side on that one.
    /// Each arrived a minute after the one before it, from the resume that ended the first on.
    /// </summary>
    private async Task<TenantContext> CutHistoryAsync()
    {
        var tenant = await NewTenantAsync();
        await StoreTreatmentsAsync(tenant, PumpEvent("first", "Pump Suspend", Cut0));
        await StoreTreatmentsAsync(tenant, PumpEvent("ends", "Pump Resume", Cut0.AddMinutes(120)));
        await StoreTreatmentsAsync(tenant, PumpEvent("covered", "Pump Suspend", Cut0.AddMinutes(90)));
        await StoreTreatmentsAsync(tenant, PumpEvent("late", "Pump Resume", Cut0.AddMinutes(60)));
        await ArriveAsync(tenant, "first", Cut0.AddMinutes(1));
        await ArriveAsync(tenant, "ends", Cut0.AddMinutes(121));
        await ArriveAsync(tenant, "covered", Cut0.AddMinutes(122));
        await ArriveAsync(tenant, "late", Cut0.AddMinutes(123));
        await SetMetadataAsync(tenant, Cut0.AddMinutes(90), NoteAndSide);
        return tenant;
    }

    private const string NoteAndSide = """coalesce(metadata, '{}'::jsonb) || '{"note": "site change", "side": "left"}'::jsonb""";

    /// <summary>Sets the metadata of the live suspension starting at <paramref name="start"/> to the SQL <paramref name="expression"/>.</summary>
    private async Task SetMetadataAsync(TenantContext tenant, DateTime start, string expression)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            $"""
            UPDATE state_spans SET metadata = {expression}
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NULL AND start_timestamp = @start
            """,
            ("tenant", tenant.TenantId), ("start", start))).Should().Be(1);
    }

    /// <summary>
    /// The rebuild from <see cref="CutWindow"/>, stopped once call <paramref name="call"/> of
    /// <paramref name="step"/> has committed, and run again after <paramref name="between"/>.
    /// </summary>
    /// <returns>How many resets were made.</returns>
    private async Task<int> StopAfterAsync(TenantContext tenant, string step, int call, Func<Task>? between = null)
    {
        var calls = 0;
        var (resets, _) = await RunJobFailingOnceAsync(
            tenant, _ => false, stopsAfter: method => method.Name == step && ++calls == call, from: CutWindow, between: between);
        return resets;
    }

    private sealed record CarriedRow(DateTime Start, DateTime? End, DateTime CreatedAt, string? Note, string? Side);

    private async Task<List<CarriedRow>> CarriedAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            """
            SELECT start_timestamp, end_timestamp, created_at, metadata ->> 'note', metadata ->> 'side'
            FROM state_spans WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NULL
            ORDER BY start_timestamp
            """,
            r => new CarriedRow(
                r.GetDateTime(0), Nullable(r, 1), r.GetDateTime(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4)),
            ("tenant", tenant.TenantId));
    }

    /// <summary>Runs the rebuild of the suspensions from <paramref name="from"/> until it is done.</summary>
    private async Task RebuildFromAsync(TenantContext tenant, DateTime from)
    {
        var startMinute = PumpModeSpanRefold.WholeMinutes(from);
        DateTimeOffset? at = null;
        while (true)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
            var outcome = await PumpModeSpanRefold.RunAsync(
                new JobRun(tenant, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), startMinute, at,
                PumpFoldSpans.Suspensions, moveEndsWithStarts: false, PumpModeSpanRefold.InputsPerRun,
                NullLogger.Instance, default);
            if (outcome is not JobOutcome.Resumed resumed)
                break;
            at = resumed.Cursor!.At;
        }
    }

    /// <summary>What a span says apart from its row, with when it arrived.</summary>
    private static (string Category, string State, (string? Key, DateTime Start, DateTime? End, bool Superseded) Content,
        DateTime CreatedAt) Rebuilt(SpanRow row) => (row.Category, row.State, Content(row), row.CreatedAt);

    private static bool IsSuspension(SpanRow row) => row.Category == "PumpMode" && row.State == Suspended;

    /// <summary>
    /// S1 at <see cref="T0"/> resumed by R1, the suspension A dated <see cref="TA"/> and stored 30 seconds
    /// after S1, a day ahead, and S3 at <see cref="T3"/> resumed by R3, each other stored when dated, with the
    /// spans after S1 set to <paramref name="stored"/> and S1 ended where A starts.
    /// </summary>
    private async Task<TenantContext> HistoryAsync(Stored stored)
    {
        var tenant = await NewTenantAsync();
        await StoreStatusesAsync(tenant, Status("s1", T0, suspended: true));
        await StoreStatusesAsync(tenant, Status("r1", R1, suspended: false));
        await StoreStatusesAsync(tenant, Status("s3", T3, suspended: true));
        await StoreStatusesAsync(tenant, Status("r3", R3, suspended: false));
        await StoreTreatmentsAsync(tenant, PumpEvent("ahead", "Pump Suspend", TA));
        await ArriveAsync(tenant, "s1", T0);
        await ArriveAsync(tenant, "ahead", AArrived);
        await ArriveAsync(tenant, "r1", R1);
        await ArriveAsync(tenant, "s3", T3);
        await ArriveAsync(tenant, "r3", R3);

        var spans = await SuspensionsAsync(tenant);
        spans.Keys.Should().Equal([T0, TA, T3], "the folds stored each suspension");
        switch (stored)
        {
            case Stored.AheadEndingAtItsStart:
                await ShapeAsync(tenant, TA, end: TA, createdAt: AArrived);
                break;
            case Stored.AheadEndedByTheNextSuspension:
                await ShapeAsync(tenant, TA, end: T3, supersededBy: T3, createdAt: AArrived);
                break;
            case Stored.AheadAbsorbingTheNextSuspension:
                await ShapeAsync(tenant, TA, end: R3, createdAt: AArrived);
                await using (var conn = await OpenPostgresAsync())
                {
                    await conn.ExecuteAsync(
                        "DELETE FROM state_spans WHERE tenant_id = @tenant AND id = @id", ("tenant", tenant.TenantId), ("id", spans[T3].Id));
                }
                break;
        }

        await ShapeAsync(tenant, T0, end: TA, supersededBy: TA);
        (await AllSpansAsync(tenant)).Should().NotContain(s => s.Category == "PumpMode" && s.End == null);
        return tenant;
    }

    /// <summary>
    /// What the current folds make of the records <see cref="HistoryAsync"/> stores, each as it arrived: R1
    /// overtakes A, which ends at its own start, so S1 ends at R1 and S3 opens its own span, and nothing is
    /// left open.
    /// </summary>
    private async Task AssertRebuiltAsync(TenantContext tenant)
    {
        var spans = await SuspensionsAsync(tenant);
        spans.Keys.Should().Equal([T0, TA, T3]);
        spans[T0].End.Should().Be(R1);
        spans[T0].SupersededBy.Should().BeNull();
        spans[TA].End.Should().Be(TA, "A was ahead when it arrived and R1 overtook it");
        spans[T3].End.Should().Be(R3);
        spans[T3].SupersededBy.Should().BeNull();
        spans[TA].CreatedAt.Should().Be(AArrived, "a rebuilt span keeps the arrival of the record that opened it");
        spans.Values.Should().NotContain(s => s.End == null);
    }

    private static Treatment PumpEvent(string id, string eventType, DateTime at) => new()
    {
        Id = id + Guid.NewGuid().ToString("N")[..12],
        EventType = eventType,
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        EnteredBy = "AndroidAPS",
    };

    private static Treatment Override(string id, DateTime at) => new()
    {
        Id = id + Guid.NewGuid().ToString("N")[..12],
        EventType = "Temporary Override",
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        Reason = "Running",
        EnteredBy = "AndroidAPS",
    };

    private static V4Models.DeviceEvent ConnectorEvent(DeviceEventType type, DateTime at, string? legacyId, string source = DataSources.TConnectSyncConnector) => new()
    {
        EventType = type,
        Timestamp = at,
        LegacyId = legacyId,
        DataSource = source,
        Device = source,
    };

    private async Task StoreTreatmentsAsync(TenantContext tenant, params Treatment[] treatments)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    private Task<(int Runs, JobCursor? Window)> RunJobAsync(
        TenantContext tenant, int inputsPerRun = PumpModeSpanRefold.InputsPerRun, JobCursor? cursor = null) =>
        RunToDoneAsync(
            new RefoldCutShortPumpModeSpansJob(NullLogger<RefoldCutShortPumpModeSpansJob>.Instance, inputsPerRun), tenant, cursor);

    private Task<(int Resets, JobCursor? FailedFrom)> RunJobFailingOnceAsync(
        TenantContext tenant, Func<MethodInfo, bool> failsAt, int inputsPerRun = PumpModeSpanRefold.InputsPerRun,
        Func<MethodInfo, bool>? stopsAfter = null, JobCursor? from = null, Func<Task>? between = null) =>
        RunFailingOnceAsync(
            new RefoldCutShortPumpModeSpansJob(NullLogger<RefoldCutShortPumpModeSpansJob>.Instance, inputsPerRun), tenant, failsAt,
            stopsAfter, from, between);

    private async Task NoteAsync(TenantContext tenant, DateTime start)
    {
        await using var conn = await OpenPostgresAsync();
        (await conn.ExecuteAsync(
            """
            UPDATE state_spans SET metadata = coalesce(metadata, '{}'::jsonb) || '{"note": "site change"}'::jsonb
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NULL AND start_timestamp = @start
            """,
            ("tenant", tenant.TenantId), ("start", start))).Should().Be(1);
    }

    private async Task<string?> NoteOfAsync(TenantContext tenant, DateTime start)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<string?>(
            """
            SELECT metadata ->> 'note' FROM state_spans
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND deleted_at IS NULL AND start_timestamp = @start
            """,
            ("tenant", tenant.TenantId), ("start", start));
    }

    /// <summary>Sets when the server stored the snapshot or device event whose legacy id starts with <paramref name="prefix"/>.</summary>
    private async Task ArriveAsync(TenantContext tenant, string prefix, DateTime at)
    {
        await using var conn = await OpenPostgresAsync();
        var stored = 0;
        foreach (var table in new[] { "pump_snapshots", "device_events" })
        {
            stored += await conn.ExecuteAsync(
                $"UPDATE {table} SET sys_created_at = @at WHERE tenant_id = @tenant AND legacy_id LIKE @prefix",
                ("at", at), ("tenant", tenant.TenantId), ("prefix", prefix + "%"));
        }

        stored.Should().Be(1);
    }

    /// <summary>
    /// Sets the suspension starting at <paramref name="start"/> to end at <paramref name="end"/>, naming the
    /// suspension starting at <paramref name="supersededBy"/> as what ended it when given, and as arrived at
    /// <paramref name="createdAt"/> when given.
    /// </summary>
    private async Task ShapeAsync(
        TenantContext tenant, DateTime start, DateTime? end, DateTime? supersededBy = null, DateTime? createdAt = null)
    {
        await using var conn = await OpenPostgresAsync();
        var pointer = supersededBy is null
            ? "NULL"
            : """
              (SELECT n.id FROM state_spans n WHERE n.tenant_id = @tenant AND n.category = 'PumpMode'
                 AND n.state = @state AND n.deleted_at IS NULL AND n.start_timestamp = @by)
              """;
        var updated = await conn.ExecuteAsync(
            $"""
            UPDATE state_spans SET end_timestamp = {(end is null ? "NULL" : "@end")}, superseded_by_id = {pointer},
              created_at = {(createdAt is null ? "created_at" : "@created")}
            WHERE tenant_id = @tenant AND category = 'PumpMode' AND state = @state AND deleted_at IS NULL
              AND start_timestamp = @start
            """,
            ("tenant", tenant.TenantId), ("state", Suspended), ("start", start),
            ("end", end ?? start), ("by", supersededBy ?? start), ("created", createdAt ?? start));
        updated.Should().Be(1);
    }

    /// <summary>
    /// Ends the real suspension starting at <paramref name="start"/> at the start of the one dated ahead, which
    /// names it as its superseder, and leaves the ahead one open, or ended at its own start.
    /// </summary>
    private async Task CutShortAsync(TenantContext tenant, DateTime start, bool aheadEndsNothing)
    {
        await ShapeAsync(tenant, Ahead, end: aheadEndsNothing ? Ahead : null);
        await ShapeAsync(tenant, start, end: Ahead, supersededBy: Ahead);

        var spans = await SuspensionsAsync(tenant);
        spans[start].End.Should().Be(Ahead);
        spans[start].SupersededBy.Should().Be(spans[Ahead].Id);
    }

    private async Task DeleteDeviceEventAsync(TenantContext tenant, string idPrefix)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            "DELETE FROM device_events WHERE tenant_id = @tenant AND legacy_id LIKE @prefix",
            ("tenant", tenant.TenantId), ("prefix", idPrefix + "%"));
    }

    private async Task<Dictionary<DateTime, SpanRow>> SuspensionsAsync(TenantContext tenant) =>
        (await AllSpansAsync(tenant))
            .Where(s => s.Category == "PumpMode" && s.State == Suspended)
            .ToDictionary(s => s.Start);

    private Task<List<SpanRow>> OtherCategoriesAsync(TenantContext tenant) =>
        ReadSpansAsync(tenant, liveOnly: true, "AND category <> 'PumpMode'");

    private Task<List<SpanRow>> AllSpansAsync(TenantContext tenant) => ReadSpansAsync(tenant, liveOnly: true);
}
