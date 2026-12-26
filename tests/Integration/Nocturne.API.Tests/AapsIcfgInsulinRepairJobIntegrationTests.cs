using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using TreatmentModel = Nocturne.Core.Models.Treatment;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>aaps-icfg-insulin-repair-v3</c> job links the AAPS boluses stored with an <c>icfg</c> and no patient
/// insulin to the insulin their label names, and links the AAPS profile switches that carry an <c>icfg</c> the
/// same way, and clears the curve the legacy write invented for the <c>icfg</c> from both. It also repairs a
/// temp basal that holds the shape of such a context, whatever its <c>app</c>.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class AapsIcfgInsulinRepairJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = "aaps-icfg-insulin-repair-v3";

    public AapsIcfgInsulinRepairJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private readonly DateTimeOffset _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-90).ToUnixTimeMilliseconds());

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Fact]
    public async Task It_links_the_unlinked_boluses_whose_label_names_an_insulin_and_leaves_the_others()
    {
        var other = await OtherTenantAsync();
        var (matched, unmatched, notAaps, noTimes, otherTenant) = (NewId(), NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main,
            Bolus(matched, "AAPS", name), Bolus(unmatched, null, "Mystery-" + unmatched),
            Bolus(notAaps, "xDrip", name, "xDrip+"), Bolus(noTimes, "AAPS", name));
        await StoreAsync(other, Bolus(otherTenant, "AAPS", name));
        var fiasp = await AddInsulinAsync(Main, name);
        await InventCurveAsync(matched, unmatched, notAaps, noTimes, otherTenant);
        await ExecuteAsync($"UPDATE boluses SET insulin_context = jsonb_set(insulin_context, '{{Dia}}', '0') WHERE legacy_id = '{noTimes}'");
        var insulinsBefore = await InsulinCountAsync();
        var before = await BolusesAsync(matched, unmatched, notAaps, noTimes, otherTenant);

        await RunJobAsync(Main);

        var after = await BolusesAsync(matched, unmatched, notAaps, noTimes, otherTenant);
        after[matched].InsulinId.Should().Be(fiasp.Id.ToString());
        after[matched].Curve.Should().BeNull("AAPS sent no curve");
        after[unmatched].InsulinId.Should().Be(Guid.Empty.ToString(), "no insulin the person has carries the label");
        after[unmatched].Curve.Should().BeNull();
        foreach (var untouched in new[] { notAaps, noTimes, otherTenant })
            after[untouched].Should().Be(before[untouched], "{0} is not an AAPS dose of this tenant that holds an icfg insulin; the job touches only those by design", untouched);
        foreach (var repaired in new[] { matched, unmatched })
        {
            after[repaired].Timing.Should().Be(before[repaired].Timing, "the icfg's own name, DIA, peak and concentration stay");
        }
        (await InsulinCountAsync()).Should().Be(insulinsBefore, "no insulin is made from a label");
    }

    [Fact]
    public async Task It_clears_the_invented_curve_of_an_aaps_profile_switch_and_no_other()
    {
        var (aaps, careportal) = (NewId(), NewId());
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS"), ProfileSwitch(careportal, _at.AddMinutes(30), "careportal"));
        await ExecuteAsync($$"""
            UPDATE profile_activations SET snapshot = jsonb_set(snapshot, '{Insulin,Curve}', '"rapid-acting"')
            WHERE legacy_id = ANY (@ids)
            """, [aaps, careportal]);
        var before = await ActivationCurvesAsync(aaps, careportal);
        before.Values.Should().OnlyContain(c => c == "rapid-acting");

        await RunJobAsync(Main);

        var after = await ActivationCurvesAsync(aaps, careportal);
        after[aaps].Should().BeNull();
        after[careportal].Should().Be("rapid-acting", "the job touches only the profile switches AAPS uploaded, by design");
    }

    [Fact]
    public async Task It_links_the_unlinked_aaps_profile_switches_whose_label_names_a_basal_insulin_and_leaves_the_others()
    {
        var (matched, unmatched, careportal, linked) = (NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main,
            ProfileSwitch(matched, _at, "openaps://AndroidAPS", name),
            ProfileSwitch(unmatched, _at.AddMinutes(10), "openaps://AndroidAPS", "Mystery-" + unmatched),
            ProfileSwitch(careportal, _at.AddMinutes(20), "careportal", name),
            ProfileSwitch(linked, _at.AddMinutes(30), "openaps://AndroidAPS", name));
        var fiasp = await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        var elsewhere = Guid.NewGuid().ToString();
        await ExecuteAsync(
            $"UPDATE profile_activations SET snapshot = jsonb_set(snapshot, '{{Insulin,PatientInsulinId}}', to_jsonb('{elsewhere}'::text)) WHERE legacy_id = '{linked}'");
        var insulinsBefore = await InsulinCountAsync();
        var before = await ActivationInsulinsAsync(matched, unmatched, careportal, linked);

        await RunJobAsync(Main);

        var after = await ActivationInsulinsAsync(matched, unmatched, careportal, linked);
        after[matched].InsulinId.Should().Be(fiasp.Id.ToString());
        after[unmatched].Should().Be(before[unmatched], "no insulin the person has carries the label");
        after[unmatched].InsulinId.Should().Be(Guid.Empty.ToString());
        after[careportal].Should().Be(before[careportal], "the job touches only the profile switches AAPS uploaded");
        after[linked].Should().Be(before[linked], "a switch already linked is not the job's");
        after[linked].InsulinId.Should().Be(elsewhere);
        (await InsulinCountAsync()).Should().Be(insulinsBefore, "no insulin is made from a label");
    }

    [Fact]
    public async Task A_bolus_only_insulin_is_not_linked_to_a_profile_switch()
    {
        var aaps = NewId();
        var name = "Fiasp-" + aaps;
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS", name));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Bolus);

        await RunJobAsync(Main);

        (await ActivationInsulinsAsync(aaps))[aaps].InsulinId.Should().Be(Guid.Empty.ToString());
    }

    [Fact]
    public async Task A_linked_profile_switch_reads_back_through_the_repository_as_the_link_of_what_it_held()
    {
        var aaps = NewId();
        var name = "Fiasp-" + aaps;
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS", name));
        var fiasp = await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        var before = await ReadActivationAsync(Main);

        await RunJobAsync(Main);

        var after = await ReadActivationAsync(Main);
        var expected = V4Models.PatientInsulinLinker.Link(before.Snapshot!.Insulin!, [fiasp], V4Models.InsulinRole.Basal);
        expected.Should().NotBeNull();
        expected!.PatientInsulinId.Should().Be(fiasp.Id);
        after.Snapshot!.Insulin.Should().Be(expected);
        after.Snapshot.Should().BeEquivalentTo(before.Snapshot, o => o.Excluding(x => x.Insulin));
        after.Should().BeEquivalentTo(before, o => o.Excluding(a => a.Snapshot).Excluding(a => a.ModifiedAt));
    }

    [Fact]
    public async Task A_profile_switch_whose_context_holds_no_dia_is_left_alone()
    {
        var aaps = NewId();
        var name = "Fiasp-" + aaps;
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS", name));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        await ExecuteAsync(
            $"UPDATE profile_activations SET snapshot = jsonb_set(snapshot, '{{Insulin,Dia}}', '0') WHERE legacy_id = '{aaps}'");
        var before = await ActivationInsulinsAsync(aaps);

        await RunJobAsync(Main);

        (await ActivationInsulinsAsync(aaps)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_second_run_writes_no_profile_switch()
    {
        var (matched, unmatched) = (NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main,
            ProfileSwitch(matched, _at, "openaps://AndroidAPS", name),
            ProfileSwitch(unmatched, _at.AddMinutes(10), "openaps://AndroidAPS", "Mystery-" + unmatched));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        await InventActivationCurveAsync(matched, unmatched);
        await RunJobAsync(Main);
        var first = await ActivationInsulinsAsync(matched, unmatched);

        await RunJobAsync(Main);

        (await ActivationInsulinsAsync(matched, unmatched)).Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var (matched, unmatched, aaps) = (NewId(), NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreAsync(Main, Bolus(matched, "AAPS", name), Bolus(unmatched, "AAPS", "Mystery-" + unmatched),
            ProfileSwitch(aaps, _at, "openaps://AndroidAPS"));
        await AddInsulinAsync(Main, name);
        await InventCurveAsync(matched, unmatched);
        await RunJobAsync(Main);
        var first = await BolusesAsync(matched, unmatched);
        var firstActivation = await ActivationCurvesAsync(aaps);

        await RunJobAsync(Main);

        (await BolusesAsync(matched, unmatched)).Should().BeEquivalentTo(first);
        (await ActivationCurvesAsync(aaps)).Should().BeEquivalentTo(firstActivation);
    }

    [Fact]
    public async Task A_run_resumed_in_the_activation_phase_skips_the_boluses_and_still_clears_the_activations()
    {
        var (bolus, aaps) = (NewId(), NewId());
        var name = "Fiasp-" + bolus;
        await StoreAsync(Main, Bolus(bolus, "AAPS", name), ProfileSwitch(aaps, _at, "openaps://AndroidAPS"));
        await AddInsulinAsync(Main, name);
        await InventCurveAsync(bolus);
        await InventActivationCurveAsync(aaps);
        var before = await BolusesAsync(bolus);

        await RunJobAsync(Main, new JobCursor(Page: 1));

        (await BolusesAsync(bolus)).Should().BeEquivalentTo(before, "the bolus phase was finished by the run that left the cursor");
        (await ActivationCurvesAsync(aaps))[aaps].Should().BeNull();
    }

    [Fact]
    public async Task A_run_cut_short_leaves_a_cursor_that_carries_the_phase_so_the_resumed_runs_reach_the_activations()
    {
        var (bolus, aaps) = (NewId(), NewId());
        var name = "Fiasp-" + bolus;
        await StoreAsync(Main, Bolus(bolus, "AAPS", name), ProfileSwitch(aaps, _at, "openaps://AndroidAPS"));
        var fiasp = await AddInsulinAsync(Main, name);
        await InventCurveAsync(bolus);
        await InventActivationCurveAsync(aaps);
        var job = new AapsIcfgInsulinRepairJob(NullLogger<AapsIcfgInsulinRepairJob>.Instance, pagesPerRun: 1);

        JobCursor? cursor = null;
        var runs = 0;
        JobOutcome outcome;
        do
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(JobName));
            outcome = await job.RunAsync(new JobRun(Main, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            cursor = (outcome as JobOutcome.Resumed)?.Cursor;
        }
        while (outcome is JobOutcome.Resumed && ++runs < 10);

        outcome.Should().Be(JobOutcome.Done, "each cut run leaves the cursor the next one resumes from");
        (await BolusesAsync(bolus))[bolus].InsulinId.Should().Be(fiasp.Id.ToString());
        (await ActivationCurvesAsync(aaps))[aaps].Should().BeNull();
    }

    [Fact]
    public async Task A_run_resumed_after_a_candidate_repairs_only_the_rows_that_follow_it()
    {
        var (first, second) = (NewId(), NewId());
        var name = "Fiasp-" + first;
        await StoreAsync(Main, Bolus(first, "AAPS", name), Bolus(second, "AAPS", name));
        var fiasp = await AddInsulinAsync(Main, name);
        await InventCurveAsync(first, second);
        var ordered = await QueryAsync(
            """SELECT id, legacy_id, "timestamp" FROM boluses WHERE legacy_id = ANY (@ids) ORDER BY "timestamp", id""",
            r => (r.GetGuid(0), r.GetString(1), r.GetDateTime(2)), ("ids", new[] { first, second }));

        await RunJobAsync(Main, new JobCursor(At: new DateTimeOffset(ordered[0].Item3), Id: ordered[0].Item1, Page: 0));

        var after = await BolusesAsync(ordered[0].Item2, ordered[1].Item2);
        after[ordered[0].Item2].InsulinId.Should().Be(Guid.Empty.ToString(), "the cursor had passed it");
        after[ordered[1].Item2].InsulinId.Should().Be(fiasp.Id.ToString());

        await RunJobAsync(Main, new JobCursor(Id: ordered[1].Item1, Page: 0));

        (await BolusesAsync(ordered[0].Item2))[ordered[0].Item2].InsulinId
            .Should().Be(fiasp.Id.ToString(), "a cursor with no date is an older version's place in another order");
    }

    [Theory]
    [InlineData("boluses", 0, "\"timestamp\", insulin, automatic", "1, false")]
    [InlineData("temp_basals", 2, "start_timestamp, origin", "'Algorithm'")]
    public async Task A_page_over_records_that_are_not_the_jobs_ends_after_the_rows_it_read(string table, int phase, string columns, string value)
    {
        var other = await OtherTenantAsync();
        await ExecuteAsync($"""
            INSERT INTO {table} (id, tenant_id, {columns})
            SELECT gen_random_uuid(), '{other.TenantId}', timestamptz '{_at:O}' + n * interval '1 second', {value}
            FROM generate_series(1, {TenantSweepPaging.PageSize + 1}) n
            """);
        var job = new AapsIcfgInsulinRepairJob(NullLogger<AapsIcfgInsulinRepairJob>.Instance, pagesPerRun: 1);

        await using var scope = TenantJobScope.Open(Fixture.Services, other, JobScheduler.AuditEndpointOf(JobName));
        var outcome = await job.RunAsync(new JobRun(other, new JobCursor(Page: phase), 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);

        var cursor = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor!;
        (cursor.Page, cursor.At).Should().Be((phase, _at.AddSeconds(TenantSweepPaging.PageSize)));
    }

    [Fact]
    public async Task A_run_that_only_links_a_profile_switch_announces_it_and_clears_the_statistics()
    {
        var other = await OtherTenantAsync();
        var changes = new RecordingRecordChanges();
        var cache = new Mock<ITenantCache>();
        var aaps = NewId();
        var name = "Fiasp-" + aaps;
        await StoreAsync(other, ProfileSwitch(aaps, _at, "openaps://AndroidAPS", name));
        var fiasp = await AddInsulinAsync(other, name, V4Models.InsulinRole.Both);

        await RunJobAsync(other, services: new OverridingServices.Builder().With<IRecordChangePublisher>(changes).With(cache.Object));

        (await ActivationInsulinsAsync(aaps))[aaps].InsulinId.Should().Be(fiasp.Id.ToString());
        changes.Batches.Should().ContainSingle().Which.Changes.Select(c => c.RecordType)
            .Should().Contain(typeof(V4Models.ProfileActivation));
        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_counts_of_the_boluses_and_the_profile_switches_are_reported_apart()
    {
        var other = await OtherTenantAsync();
        var (bolusLinked, bolusNone1, bolusNone2) = (NewId(), NewId(), NewId());
        var (switchLinked1, switchLinked2, switchNone) = (NewId(), NewId(), NewId());
        var name = "Fiasp-" + bolusLinked;
        await StoreAsync(other,
            Bolus(bolusLinked, "AAPS", name), Bolus(bolusNone1, "AAPS", "Mystery-" + bolusNone1), Bolus(bolusNone2, "AAPS", "Mystery-" + bolusNone2),
            ProfileSwitch(switchLinked1, _at, "openaps://AndroidAPS", name),
            ProfileSwitch(switchLinked2, _at.AddMinutes(10), "openaps://AndroidAPS", name),
            ProfileSwitch(switchNone, _at.AddMinutes(20), "openaps://AndroidAPS", "Mystery-" + switchNone));
        await AddInsulinAsync(other, name, V4Models.InsulinRole.Both);
        await InventCurveAsync(bolusLinked);
        await InventActivationCurveAsync(switchLinked1, switchLinked2);
        var logger = new ListLogger<AapsIcfgInsulinRepairJob>();
        var job = new AapsIcfgInsulinRepairJob(logger);

        await using var scope = TenantJobScope.Open(Fixture.Services, other, JobScheduler.AuditEndpointOf(JobName));
        (await job.RunAsync(new JobRun(other, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);

        var counts = logger.Properties.Should().ContainSingle().Which;
        counts["Linked"].Should().Be(1);
        counts["Unmatched"].Should().Be(2);
        counts["Cleared"].Should().Be(1);
        counts["LinkedActivations"].Should().Be(2);
        counts["UnmatchedActivations"].Should().Be(1);
        counts["ClearedActivations"].Should().Be(2);
    }

    [Fact]
    public async Task A_run_that_repairs_rows_announces_them_and_clears_the_statistics_and_one_that_repairs_none_does_not()
    {
        var changes = new RecordingRecordChanges();
        var cache = new Mock<ITenantCache>();
        var (bolus, aaps) = (NewId(), NewId());
        await StoreAsync(Main, Bolus(bolus, "AAPS", "Fiasp-" + bolus), ProfileSwitch(aaps, _at, "openaps://AndroidAPS"));
        await InventCurveAsync(bolus);
        await InventActivationCurveAsync(aaps);

        await RunJobAsync(Main, services: new OverridingServices.Builder().With<IRecordChangePublisher>(changes).With(cache.Object));

        changes.Batches.Should().ContainSingle().Which.Changes.Select(c => c.RecordType)
            .Should().BeEquivalentTo([typeof(V4Models.Bolus), typeof(V4Models.ProfileActivation), typeof(V4Models.TempBasal)]);
        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);

        changes.Clear();
        cache.Invocations.Clear();
        await RunJobAsync(Main, services: new OverridingServices.Builder().With<IRecordChangePublisher>(changes).With(cache.Object));

        changes.Batches.Should().BeEmpty();
        cache.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task It_links_the_temp_basals_of_the_icfg_shape_whatever_their_app_and_clears_their_invented_curve()
    {
        var (aaps, noApp, careportal, unmatched) = (NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + aaps;
        await StoreTempBasalsAsync(Main,
            (aaps, "AAPS", name), (noApp, null, name), (careportal, "careportal", name), (unmatched, null, "Mystery-" + unmatched));
        var fiasp = await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        var insulinsBefore = await InsulinCountAsync();
        var before = await TempBasalsAsync(aaps, noApp, careportal, unmatched);

        await RunJobAsync(Main);

        var after = await TempBasalsAsync(aaps, noApp, careportal, unmatched);
        foreach (var linked in new[] { aaps, noApp, careportal })
        {
            after[linked].InsulinId.Should().Be(fiasp.Id.ToString());
            after[linked].Curve.Should().BeNull("AAPS sent no curve");
            after[linked].Timing.Should().Be(before[linked].Timing, "the icfg's own name, DIA, peak and concentration stay");
        }
        after[unmatched].InsulinId.Should().Be(Guid.Empty.ToString(), "no insulin the person has carries the label");
        after[unmatched].Curve.Should().BeNull();
        after[unmatched].Timing.Should().Be(before[unmatched].Timing);
        (await InsulinCountAsync()).Should().Be(insulinsBefore, "no insulin is made from a label");
    }

    [Fact]
    public async Task A_temp_basal_is_linked_to_a_basal_insulin_and_not_to_a_bolus_only_one()
    {
        var (basal, bolusOnly) = (NewId(), NewId());
        var (basalName, bolusName) = ("Fiasp-" + basal, "Lyumjev-" + bolusOnly);
        await StoreTempBasalsAsync(Main, (basal, null, basalName), (bolusOnly, null, bolusName));
        var fiasp = await AddInsulinAsync(Main, basalName, V4Models.InsulinRole.Basal);
        await AddInsulinAsync(Main, bolusName, V4Models.InsulinRole.Bolus);

        await RunJobAsync(Main);

        var after = await TempBasalsAsync(basal, bolusOnly);
        after[basal].InsulinId.Should().Be(fiasp.Id.ToString());
        after[bolusOnly].InsulinId.Should().Be(Guid.Empty.ToString());
    }

    [Fact]
    public async Task A_temp_basal_that_is_not_of_the_icfg_shape_is_left_alone()
    {
        var (otherCurve, noCurve, linked, noDia, noPeak, deleted) = (NewId(), NewId(), NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + otherCurve;
        await StoreTempBasalsAsync(Main, (otherCurve, "AAPS", name), (noCurve, "AAPS", name), (linked, "AAPS", name),
            (noDia, "AAPS", name), (noPeak, "AAPS", name), (deleted, "AAPS", name));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        var elsewhere = Guid.NewGuid().ToString();
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = jsonb_set(insulin_context, '{{Curve}}', '\"ultra-rapid\"') WHERE legacy_id = '{otherCurve}'");
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = insulin_context - 'Curve' WHERE legacy_id = '{noCurve}'");
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = jsonb_set(insulin_context, '{{PatientInsulinId}}', to_jsonb('{elsewhere}'::text)) WHERE legacy_id = '{linked}'");
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = jsonb_set(insulin_context, '{{Dia}}', '0') WHERE legacy_id = '{noDia}'");
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = jsonb_set(insulin_context, '{{Peak}}', '0') WHERE legacy_id = '{noPeak}'");
        await ExecuteAsync($"UPDATE temp_basals SET deleted_at = now() WHERE legacy_id = '{deleted}'");
        var ids = new[] { otherCurve, noCurve, linked, noDia, noPeak, deleted };
        var before = await TempBasalsAsync(ids);

        await RunJobAsync(Main);

        (await TempBasalsAsync(ids)).Should().BeEquivalentTo(before);
        before[linked].InsulinId.Should().Be(elsewhere);
    }

    [Fact]
    public async Task A_second_run_writes_no_temp_basal()
    {
        var (matched, unmatched) = (NewId(), NewId());
        var name = "Fiasp-" + matched;
        await StoreTempBasalsAsync(Main, (matched, "AAPS", name), (unmatched, null, "Mystery-" + unmatched));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        await RunJobAsync(Main);
        var first = await TempBasalsAsync(matched, unmatched);
        first[matched].InsulinId.Should().NotBe(Guid.Empty.ToString());

        await RunJobAsync(Main);

        (await TempBasalsAsync(matched, unmatched)).Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task A_run_resumed_in_the_temp_basal_phase_skips_the_earlier_phases_and_still_repairs_the_temp_basals()
    {
        var (bolus, tempBasal) = (NewId(), NewId());
        var name = "Fiasp-" + bolus;
        await StoreAsync(Main, Bolus(bolus, "AAPS", name));
        await StoreTempBasalsAsync(Main, (tempBasal, null, name));
        await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        await InventCurveAsync(bolus);
        var before = await BolusesAsync(bolus);

        await RunJobAsync(Main, new JobCursor(Page: 2));

        (await BolusesAsync(bolus)).Should().BeEquivalentTo(before, "the bolus phase was finished by the run that left the cursor");
        (await TempBasalsAsync(tempBasal))[tempBasal].Curve.Should().BeNull();
    }

    [Fact]
    public async Task A_run_cut_short_leaves_a_cursor_that_carries_the_phase_so_the_resumed_runs_reach_the_temp_basals()
    {
        var (aaps, tempBasal) = (NewId(), NewId());
        var name = "Fiasp-" + aaps;
        await StoreAsync(Main, ProfileSwitch(aaps, _at, "openaps://AndroidAPS", name));
        await StoreTempBasalsAsync(Main, (tempBasal, null, name));
        var fiasp = await AddInsulinAsync(Main, name, V4Models.InsulinRole.Both);
        var job = new AapsIcfgInsulinRepairJob(NullLogger<AapsIcfgInsulinRepairJob>.Instance, pagesPerRun: 1);

        JobCursor? cursor = null;
        var runs = 0;
        JobOutcome outcome;
        do
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(JobName));
            outcome = await job.RunAsync(new JobRun(Main, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            cursor = (outcome as JobOutcome.Resumed)?.Cursor;
        }
        while (outcome is JobOutcome.Resumed && ++runs < 10);

        outcome.Should().Be(JobOutcome.Done);
        (await TempBasalsAsync(tempBasal))[tempBasal].InsulinId.Should().Be(fiasp.Id.ToString());
    }

    [Fact]
    public async Task A_run_that_only_repairs_a_temp_basal_announces_it_and_clears_the_statistics()
    {
        var other = await OtherTenantAsync();
        var changes = new RecordingRecordChanges();
        var cache = new Mock<ITenantCache>();
        var tempBasal = NewId();
        var name = "Fiasp-" + tempBasal;
        await StoreTempBasalsAsync(other, (tempBasal, null, name));
        await AddInsulinAsync(other, name, V4Models.InsulinRole.Both);

        await RunJobAsync(other, services: new OverridingServices.Builder().With<IRecordChangePublisher>(changes).With(cache.Object));

        changes.Batches.Should().ContainSingle().Which.Changes.Select(c => c.RecordType)
            .Should().Contain(typeof(V4Models.TempBasal));
        cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_counts_of_the_temp_basals_are_reported_apart()
    {
        var other = await OtherTenantAsync();
        var (linked1, linked2, none, untouched) = (NewId(), NewId(), NewId(), NewId());
        var name = "Fiasp-" + linked1;
        await StoreTempBasalsAsync(other,
            (linked1, "AAPS", name), (linked2, null, name), (none, null, "Mystery-" + none), (untouched, null, name));
        await ExecuteAsync($"UPDATE temp_basals SET insulin_context = insulin_context - 'Curve' WHERE legacy_id = '{untouched}'");
        await AddInsulinAsync(other, name, V4Models.InsulinRole.Both);
        var logger = new ListLogger<AapsIcfgInsulinRepairJob>();
        var job = new AapsIcfgInsulinRepairJob(logger);

        await using var scope = TenantJobScope.Open(Fixture.Services, other, JobScheduler.AuditEndpointOf(JobName));
        (await job.RunAsync(new JobRun(other, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);

        var counts = logger.Properties.Should().ContainSingle().Which;
        counts["LinkedTempBasals"].Should().Be(2);
        counts["UnmatchedTempBasals"].Should().Be(1);
        counts["ClearedTempBasals"].Should().Be(3);
        counts["Linked"].Should().Be(0);
        counts["LinkedActivations"].Should().Be(0);
        counts["ClearedActivations"].Should().Be(0);
    }

    private async Task StoreTempBasalsAsync(TenantContext tenant, params (string Id, string? App, string Label)[] rows)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        var repository = scope.ServiceProvider.GetRequiredService<ITempBasalRepository>();
        foreach (var (id, app, label) in rows)
        {
            await repository.CreateAsync(
                new V4Models.TempBasal
                {
                    LegacyId = id,
                    StartTimestamp = _at.UtcDateTime,
                    EndTimestamp = _at.UtcDateTime.AddMinutes(30),
                    Rate = 1.2,
                    App = app,
                    Device = "openaps://AndroidAPS",
                    InsulinContext = new V4Models.TreatmentInsulinContext
                    {
                        InsulinName = label,
                        Dia = 5,
                        Peak = 50,
                        Curve = AapsIcfgInsulinRepairJob.InventedCurve,
                    },
                },
                WriteOrigin.Live, default);
        }
    }

    private sealed record TempBasalRow(string? InsulinId, string? Curve, string? Timing, DateTime Stamp);

    private async Task<Dictionary<string, TempBasalRow>> TempBasalsAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            """
            SELECT legacy_id, insulin_context ->> 'PatientInsulinId', insulin_context ->> 'Curve',
                   concat_ws('|', insulin_context ->> 'InsulinName', insulin_context ->> 'Dia', insulin_context ->> 'Peak', insulin_context ->> 'Concentration'),
                   sys_updated_at
            FROM temp_basals WHERE legacy_id = ANY (@ids)
            """,
            r => (r.GetString(0), new TempBasalRow(Text(r, 1), Text(r, 2), Text(r, 3), r.GetDateTime(4))),
            ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private async Task<V4Models.PatientInsulin> AddInsulinAsync(
        TenantContext tenant, string name, V4Models.InsulinRole role = V4Models.InsulinRole.Bolus)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        return await scope.ServiceProvider.GetRequiredService<IPatientInsulinRepository>().CreateAsync(
            new V4Models.PatientInsulin { Id = Guid.CreateVersion7(), Name = name, Role = role, IsCurrent = true, Dia = 5, Peak = 55 },
            WriteOrigin.Live, default);
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private TreatmentModel Bolus(string id, string? app, string label, string enteredBy = "openaps://AndroidAPS")
    {
        var properties = new Dictionary<string, object> { ["icfg"] = Icfg(label) };
        if (app is not null)
            properties["app"] = JsonSerializer.SerializeToElement(app);
        return new TreatmentModel
        {
            Id = id,
            EventType = "Correction Bolus",
            Mills = _at.ToUnixTimeMilliseconds(),
            Insulin = 1.5,
            EnteredBy = enteredBy,
            AdditionalProperties = properties,
        };
    }

    private static TreatmentModel ProfileSwitch(string id, DateTimeOffset at, string enteredBy, string label = "Fiasp") => new()
    {
        Id = id,
        EventType = "Profile Switch",
        Mills = at.ToUnixTimeMilliseconds(),
        Profile = "Default",
        EnteredBy = enteredBy,
        AdditionalProperties = new Dictionary<string, object> { ["icfg"] = Icfg(label) },
    };

    private static JsonElement Icfg(string label) => JsonSerializer.SerializeToElement(new
    {
        insulinLabel = label,
        insulinEndTime = 18000000L,
        insulinPeakTime = 3000000L,
        concentration = 1.0,
    });

    /// <summary>Writes the curve the legacy write gave every icfg into the rows, as a dose stored before the fix holds it.</summary>
    private Task InventCurveAsync(params string[] legacyIds) =>
        ExecuteAsync(
            "UPDATE boluses SET insulin_context = jsonb_set(insulin_context, '{Curve}', '\"rapid-acting\"') WHERE legacy_id = ANY (@ids)",
            legacyIds);

    private async Task<TenantContext> OtherTenantAsync()
    {
        var slug = "icfg-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Icfg");
        return new TenantContext(id, slug, "Icfg", true, false);
    }

    private async Task StoreAsync(TenantContext tenant, params TreatmentModel[] treatments)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .CreateTreatmentsAsync(treatments, WriteOrigin.Live, default);
    }

    private async Task RunJobAsync(TenantContext tenant, JobCursor? cursor = null, OverridingServices.Builder? services = null)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(JobName));
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        var provider = services?.On(scope.ServiceProvider) ?? scope.ServiceProvider;
        (await job.RunAsync(new JobRun(tenant, cursor, 0, provider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }

    private sealed record BolusRow(string? InsulinId, string? Curve, string? Timing, DateTime Stamp);

    private async Task<Dictionary<string, BolusRow>> BolusesAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            """
            SELECT legacy_id, insulin_context ->> 'PatientInsulinId', insulin_context ->> 'Curve',
                   concat_ws('|', insulin_context ->> 'InsulinName', insulin_context ->> 'Dia', insulin_context ->> 'Peak', insulin_context ->> 'Concentration'),
                   sys_updated_at
            FROM boluses WHERE legacy_id = ANY (@ids)
            """,
            r => (r.GetString(0), new BolusRow(Text(r, 1), Text(r, 2), Text(r, 3), r.GetDateTime(4))),
            ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private Task InventActivationCurveAsync(params string[] legacyIds) =>
        ExecuteAsync(
            "UPDATE profile_activations SET snapshot = jsonb_set(snapshot, '{Insulin,Curve}', '\"rapid-acting\"') WHERE legacy_id = ANY (@ids)",
            legacyIds);

    private async Task<Dictionary<string, string?>> ActivationCurvesAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            "SELECT legacy_id, snapshot -> 'Insulin' ->> 'Curve' FROM profile_activations WHERE legacy_id = ANY (@ids)",
            r => (r.GetString(0), Text(r, 1)), ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private sealed record ActivationInsulin(string? InsulinId, string? Curve, string Snapshot);

    private async Task<Dictionary<string, ActivationInsulin>> ActivationInsulinsAsync(params string[] legacyIds)
    {
        var rows = await QueryAsync(
            """
            SELECT legacy_id, snapshot -> 'Insulin' ->> 'PatientInsulinId', snapshot -> 'Insulin' ->> 'Curve', snapshot::text
            FROM profile_activations WHERE legacy_id = ANY (@ids)
            """,
            r => (r.GetString(0), new ActivationInsulin(Text(r, 1), Text(r, 2), r.GetString(3))), ("ids", legacyIds));
        rows.Should().HaveCount(legacyIds.Length, "each id holds one row");
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }

    private async Task<V4Models.ProfileActivation> ReadActivationAsync(TenantContext tenant)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        var all = await scope.ServiceProvider.GetRequiredService<IProfileActivationRepository>()
            .GetOverlappingAsync(_at.UtcDateTime.AddMinutes(-1), _at.UtcDateTime.AddMinutes(1), 10);
        return all.Single();
    }

    private async Task<long> InsulinCountAsync() =>
        (await QueryAsync("SELECT count(*) FROM patient_insulins", r => r.GetInt64(0))).Single();

    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private async Task ExecuteAsync(string sql, string[]? legacyIds = null)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, legacyIds is null ? [] : [("ids", legacyIds)]);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read, parameters);
    }
}
