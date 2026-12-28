using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The stats card renders the counts and the summary side by side, so both must come from the
/// one set of records the Treatment Log filter keeps.
/// </summary>
public class TreatmentLogControllerTests
{
    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 1, 3, 23, 59, 59, DateTimeKind.Utc);

    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<IBGCheckRepository> _bgChecks = new();
    private readonly Mock<INoteRepository> _notes = new();
    private readonly Mock<IDeviceEventRepository> _deviceEvents = new();
    private readonly Mock<IBasalInjectionRepository> _basalInjections = new();
    private readonly Mock<IStateSpanService> _spans = new();
    private static readonly Guid Tenant = Guid.NewGuid();
    private readonly Mock<IDeletedTreatmentsReader> _deleted = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly TreatmentLogController _controller;

    public TreatmentLogControllerTests()
    {
        _boluses.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Bolus { Insulin = 4, Device = "pump-a", BolusType = BolusType.Normal },
                new Bolus { Insulin = 2, Device = "pen-b" },
            ]);
        _carbs.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new CarbIntake { Carbs = 40, Device = "pump-a" },
                new CarbIntake { Carbs = 25, App = "phone-c" },
            ]);
        _bgChecks.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BGCheck { Device = "pump-a", GlucoseType = GlucoseType.Finger }]);
        _notes.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Note { Text = "Evening walk" }]);
        _deviceEvents.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DeviceEvent { EventType = DeviceEventType.SiteChange }]);
        _basalInjections.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalInjection { Notes = "pen" }]);

        _spans.Setup(s => s.GetStateSpansInCategoriesAsync(
                It.Is<IReadOnlyCollection<StateSpanCategory>>(c => c.Single() == StateSpanCategory.Override), null, From, To, null, null,
                TreatmentLogController.RecordLimit, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new StateSpan
                {
                    Category = StateSpanCategory.Override, State = "Custom", Source = "Loop",
                    Metadata = new Dictionary<string, object> { ["name"] = "Jogging" },
                },
            ]);
        _spans.Setup(s => s.GetTemporaryTargetRunsAsync(From, To, TreatmentLogController.RecordLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan { Category = StateSpanCategory.TemporaryTarget, State = "Active", Source = "aaps" }]);

        var services = new ServiceCollection()
            .AddSingleton(_boluses.Object).AddSingleton(_carbs.Object).AddSingleton(_bgChecks.Object)
            .AddSingleton(_notes.Object).AddSingleton(_deviceEvents.Object).AddSingleton(_basalInjections.Object)
            .AddSingleton(_spans.Object)
            .BuildServiceProvider();
        _controller = new TreatmentLogController(
            new TreatmentRecordsReader(services), new StatisticsService(TimeProvider.System), InsulinDeliveryReaders.Over(),
            _deleted.Object, Mock.Of<ITenantAccessor>(t => t.TenantId == Tenant), _members.Object, _subjects.Object);
        Grant(Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead);
    }

    private void Grant(params string[] scopes)
    {
        var context = new DefaultHttpContext();
        context.Items[AuthContextKeys.GrantedScopes] = new HashSet<string>(scopes);
        _controller.ControllerContext = new ControllerContext { HttpContext = context };
    }

    private async Task<TreatmentLogStats> Stats(
        TreatmentLogCategory category, string? search, int dayCount = 3, params TreatmentLogCategory[] kindsNamed)
    {
        var result = await _controller.GetStats(From, To, dayCount, category, search, kindsNamed);
        return (TreatmentLogStats)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;
    }

    [Fact]
    public async Task Unfiltered_counts_every_kind_and_summarises_every_bolus_and_carb_intake()
    {
        var stats = await Stats(TreatmentLogCategory.All, null);

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts
        {
            All = 10,
            Bolus = 2,
            Carbs = 2,
            BgCheck = 1,
            Note = 1,
            DeviceEvent = 1,
            BasalInjection = 1,
            Override = 1,
            TemporaryTarget = 1,
        });
        stats.TreatmentSummary!.BolusCount.Should().Be(2);
        stats.TreatmentSummary.CarbEntryCount.Should().Be(2);
        stats.TreatmentSummary.Totals.Insulin.Bolus.Should().Be(6);
        stats.TreatmentSummary.Totals.Food.Carbs.Should().Be(65);
        stats.TreatmentSummary.DailyCarbs.Should().BeApproximately(65.0 / 3, 0.01);
    }

    [Fact]
    public async Task The_summary_counts_of_a_running_extended_bolus_only_what_it_has_given()
    {
        _boluses.Setup(r => r.GetAsync(From, To, null, null, TreatmentLogController.RecordLimit, 0, true,
                null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Bolus { Insulin = 6, ImmediateInsulin = 2, BolusType = BolusType.Dual, Duration = 240, Timestamp = DateTime.UtcNow.AddHours(-1) },
            ]);

        (await Stats(TreatmentLogCategory.Bolus, null)).TreatmentSummary!.Totals.Insulin.Bolus.Should().BeApproximately(3, 0.01);
    }

    [Fact]
    public async Task Search_keeps_matching_records_and_the_summary_covers_only_those()
    {
        var stats = await Stats(TreatmentLogCategory.All, "  PUMP-A ");

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 3, Bolus = 1, Carbs = 1, BgCheck = 1 });
        stats.TreatmentSummary!.Totals.Insulin.Bolus.Should().Be(4);
        stats.TreatmentSummary.Totals.Food.Carbs.Should().Be(40);
    }

    [Fact]
    public async Task Category_leaves_other_kinds_out_of_counts_and_summary()
    {
        var stats = await Stats(TreatmentLogCategory.Bolus, "");

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 2, Bolus = 2 });
        stats.TreatmentSummary!.BolusCount.Should().Be(2);
        stats.TreatmentSummary.CarbEntryCount.Should().Be(0);
    }

    [Fact]
    public async Task No_summary_when_the_filter_keeps_no_boluses_or_carb_intakes()
    {
        var stats = await Stats(TreatmentLogCategory.BgCheck, null);

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 1, BgCheck = 1 });
        stats.TreatmentSummary.Should().BeNull();
    }

    [Theory]
    [InlineData("insulin", TreatmentLogCategory.Bolus, 2)]
    [InlineData("normal", TreatmentLogCategory.Bolus, 1)]
    [InlineData("finger", TreatmentLogCategory.BgCheck, 1)]
    [InlineData("evening", TreatmentLogCategory.Note, 1)]
    [InlineData("sitechange", TreatmentLogCategory.DeviceEvent, 1)]
    [InlineData("long-acting", TreatmentLogCategory.BasalInjection, 1)]
    [InlineData("phone-c", TreatmentLogCategory.Carbs, 1)]
    [InlineData("overrides", TreatmentLogCategory.Override, 1)]
    [InlineData("jogging", TreatmentLogCategory.Override, 1)]
    [InlineData("loop", TreatmentLogCategory.Override, 1)]
    [InlineData("temporary targets", TreatmentLogCategory.TemporaryTarget, 1)]
    [InlineData("aaps", TreatmentLogCategory.TemporaryTarget, 1)]
    public async Task Search_matches_kind_names_and_descriptive_fields(string search, TreatmentLogCategory kind, int expected)
    {
        var stats = await Stats(TreatmentLogCategory.All, search);

        stats.Counts.All.Should().Be(expected);
        CountOf(stats.Counts, kind).Should().Be(expected);
    }

    [Fact]
    public async Task Search_also_keeps_every_record_of_a_kind_the_reader_sees_under_that_name()
    {
        var stats = await Stats(TreatmentLogCategory.All, "evening", kindsNamed: TreatmentLogCategory.Bolus);

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 3, Bolus = 2, Note = 1 });
        stats.TreatmentSummary!.BolusCount.Should().Be(2);
    }

    [Theory]
    [InlineData(TreatmentLogCategory.Note, "evening", 1)]
    [InlineData(TreatmentLogCategory.All, null, 10)]
    [InlineData(TreatmentLogCategory.All, "  ", 10)]
    public async Task Named_kinds_neither_widen_the_category_nor_narrow_a_blank_search(
        TreatmentLogCategory category, string? search, int expected)
    {
        var stats = await Stats(category, search, kindsNamed: TreatmentLogCategory.Bolus);

        stats.Counts.All.Should().Be(expected);
    }

    [Fact]
    public async Task Search_spans_fields_of_one_record()
    {
        var stats = await Stats(TreatmentLogCategory.All, "insulin normal");

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 1, Bolus = 1 });
    }

    [Fact]
    public async Task Rejects_an_empty_range_without_reading()
    {
        var result = await _controller.GetStats(To, From);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        _boluses.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Viewer_without_treatments_or_devices_read_sees_only_bg_checks()
    {
        Grant(Scope.ReportsRead, Scope.GlucoseRead);

        var stats = await Stats(TreatmentLogCategory.All, null);

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts { All = 1, BgCheck = 1 });
        stats.TreatmentSummary.Should().BeNull();
        _boluses.VerifyNoOtherCalls();
        _carbs.VerifyNoOtherCalls();
        _notes.VerifyNoOtherCalls();
        _basalInjections.VerifyNoOtherCalls();
        _deviceEvents.VerifyNoOtherCalls();
        _spans.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Search_cannot_probe_note_text_without_treatments_read()
    {
        Grant(Scope.ReportsRead, Scope.GlucoseRead);

        var stats = await Stats(TreatmentLogCategory.Note, "evening");

        stats.Counts.Note.Should().Be(0);
        stats.Counts.All.Should().Be(0);
    }

    [Fact]
    public async Task Bg_checks_need_glucose_read_and_device_events_need_devices_read()
    {
        Grant(Scope.ReportsRead, Scope.TreatmentsRead);

        var stats = await Stats(TreatmentLogCategory.All, null);

        stats.Counts.Should().BeEquivalentTo(new TreatmentLogCounts
        {
            All = 8,
            Bolus = 2,
            Carbs = 2,
            Note = 1,
            BasalInjection = 1,
            Override = 1,
            TemporaryTarget = 1,
        });
        stats.TreatmentSummary.Should().NotBeNull();
        _bgChecks.VerifyNoOtherCalls();
        _deviceEvents.VerifyNoOtherCalls();
    }

    private static int CountOf(TreatmentLogCounts counts, TreatmentLogCategory kind) => kind switch
    {
        TreatmentLogCategory.Bolus => counts.Bolus,
        TreatmentLogCategory.Carbs => counts.Carbs,
        TreatmentLogCategory.BgCheck => counts.BgCheck,
        TreatmentLogCategory.Note => counts.Note,
        TreatmentLogCategory.DeviceEvent => counts.DeviceEvent,
        TreatmentLogCategory.BasalInjection => counts.BasalInjection,
        TreatmentLogCategory.Override => counts.Override,
        TreatmentLogCategory.TemporaryTarget => counts.TemporaryTarget,
        _ => counts.All,
    };

    private IReadOnlyCollection<TreatmentRecordKind> KindsAsked() =>
        (IReadOnlyCollection<TreatmentRecordKind>)_deleted.Invocations.Single().Arguments[0]!;

    private void Deleted(int count) =>
        _deleted.Setup(r => r.GetLatestAsync(
                It.IsAny<IReadOnlyCollection<TreatmentRecordKind>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<TreatmentRecordKind> _, int limit, CancellationToken _) =>
                [.. Enumerable.Range(0, Math.Min(count, limit)).Select(_ => new DeletedTreatment
                {
                    Kind = TreatmentRecordKind.Note, Id = Guid.NewGuid(), DeletedAt = To,
                })]);

    [Theory]
    [InlineData(2, 2, false)]
    [InlineData(3, 2, true)]
    public async Task Deleted_answers_no_more_than_the_limit_and_says_whether_older_ones_exist(
        int stored, int answered, bool hasMore)
    {
        Grant(Scope.ReportsRead, Scope.TreatmentsReadWrite);
        Deleted(stored);

        var result = await _controller.GetDeleted(limit: 2);

        var page = (DeletedTreatmentsPage)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;
        page.Records.Should().HaveCount(answered);
        page.HasMore.Should().Be(hasMore);
    }

    [Theory]
    [InlineData(Scope.GlucoseReadWrite, TreatmentRecordKind.BgCheck)]
    [InlineData(Scope.DevicesReadWrite, TreatmentRecordKind.DeviceEvent)]
    [InlineData(Scope.TreatmentsReadWrite, TreatmentRecordKind.Bolus, TreatmentRecordKind.Carbs, TreatmentRecordKind.Note,
        TreatmentRecordKind.BasalInjection, TreatmentRecordKind.TempBasal, TreatmentRecordKind.Override,
        TreatmentRecordKind.TemporaryTarget)]
    public async Task Deleted_lists_the_kinds_the_caller_may_write(string scope, params TreatmentRecordKind[] kinds)
    {
        Grant(Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, scope);
        Deleted(0);

        await _controller.GetDeleted();

        KindsAsked().Should().BeEquivalentTo(kinds);
    }

    [Fact]
    public async Task Deleted_reads_only_the_kind_asked_for()
    {
        Grant(Scope.ReportsRead, Scope.TreatmentsReadWrite);
        Deleted(0);

        await _controller.GetDeleted(TreatmentRecordKind.Carbs);

        KindsAsked().Should().Equal(TreatmentRecordKind.Carbs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TreatmentRecordKind.BgCheck)]
    public async Task Deleted_is_refused_to_a_caller_who_may_write_none_of_the_kinds(TreatmentRecordKind? kind)
    {
        Grant(kind is null
            ? [Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead]
            : [Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsReadWrite]);

        var result = await _controller.GetDeleted(kind);

        result.Result.Should().BeOfType<ScopeForbiddenResult>();
        _deleted.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Deleted_names_a_person_as_the_tenant_does_and_keeps_the_audited_name_of_one_it_does_not_know()
    {
        Grant(Scope.ReportsRead, Scope.TreatmentsReadWrite);
        var member = Guid.NewGuid();
        _members.Setup(m => m.ListPeopleAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TenantMemberRecord(
                    Guid.NewGuid(), Tenant, member, "Account name", null, true, false, false, default, null, false, false,
                    [], null, "Mom", null, false, null, null, null, From, []),
            ]);
        _subjects.Setup(s => s.GetManyAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        DeletedTreatment By(Guid? subject, string name) => new()
        {
            Kind = TreatmentRecordKind.Note,
            Id = Guid.NewGuid(),
            DeletedAt = To,
            DeletedByName = name,
            DeletedBySubjectId = subject,
        };
        _deleted.Setup(r => r.GetLatestAsync(
                It.IsAny<IReadOnlyCollection<TreatmentRecordKind>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([By(member, "Account name"), By(Guid.NewGuid(), "Erased"), By(null, "Loop phone")]);

        var result = await _controller.GetDeleted();

        ((DeletedTreatmentsPage)((OkObjectResult)result.Result!).Value!).Records.Select(r => r.DeletedByName)
            .Should().Equal("Mom", "Erased", "Loop phone");
    }
}
