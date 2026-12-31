using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Tidepool.Tests.Services;

public class TidepoolConnectorServiceTests
{
    /// <summary>
    /// When authentication fails, the sync must report failure (so the connector surfaces as
    /// unhealthy) rather than silently returning a successful, empty result, and say what the
    /// tenant has to fix: a missing token makes the data fetches return null without error. Only a
    /// refusal sends the tenant to their credentials; an outage does not.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ConnectorSyncReason.SignInCredentialsRefused)]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.SignInUnavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ConnectorSyncReason.SignInUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, ConnectorSyncReason.SignInUnavailable)]
    public async Task SyncDataAsync_LoginFails_ReportsWhatTheAnswerProves(
        HttpStatusCode loginStatus, ConnectorSyncReason expected)
    {
        var fixture = new ServiceFixture(
            new TidepoolFakeHandler { LoginSucceeds = false, LoginStatus = loginStatus });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeFalse("an authentication failure must mark the sync unhealthy");
        result.Reason.Should().Be(expected);
    }

    /// <summary>The two treatment fetches run at once, and each names its own failure.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.NotFound, ConnectorSyncReason.FetchFailed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ConnectorSyncReason.SourceUnavailable)]
    public async Task SyncDataAsync_WhenOneOfTwoFetchesFails_NamesItsCause(
        HttpStatusCode status, ConnectorSyncReason expected)
    {
        var fixture = new ServiceFixture(
            new TidepoolFakeHandler { BolusStatus = status }, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_WhenBothFetchesFail_KeepsTheCauseOfTheFirst()
    {
        var fixture = new ServiceFixture(
            new TidepoolFakeHandler { BolusJson = "<html>", FoodStatus = HttpStatusCode.NotFound }, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config, CancellationToken.None);

        result.Errors.Should().Equal("Failed to fetch Boluses", "Failed to fetch CarbIntake");
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
    }

    /// <summary>
    /// A run withdrawn while a fetch is backing off stops there, rather than spending the rest of
    /// its attempts against a source nobody is waiting on, and still resolves the tenant's
    /// in-progress indicator.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CancelledDuringFetchRetry_StopsAndEndsInAFailedPhase()
    {
        using var cts = new CancellationTokenSource();
        var handler = new TidepoolFakeHandler { DataStatus = HttpStatusCode.ServiceUnavailable };
        var fixture = new ServiceFixture(handler, retryDelayStrategy: new CancellingRetryDelayStrategy(cts));
        var progress = new RecordingProgressReporter();

        var sync = () => fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            fixture.Config,
            cts.Token,
            progress);

        await sync.Should().ThrowAsync<OperationCanceledException>();
        handler.DataCalls.Should().Be(1, "no attempt is made once the run is withdrawn");
        progress.Events.Should().NotBeEmpty();
        progress.Events[^1].Phase.Should().Be(SyncPhase.Failed);
    }

    /// <summary>
    /// A window Tidepool has no treatments for still records a count for each active treatment
    /// type: the tenant's sync card renders a badge per key, so a missing key reads as "never
    /// checked" rather than "checked, found nothing".
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTreatmentTypesAreActiveButEmpty_RecordExplicitZeros()
    {
        var fixture = new ServiceFixture(new TidepoolFakeHandler());

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Boluses] = 0,
            [SyncDataType.CarbIntake] = 0,
        });
    }

    /// <summary>
    /// Boluses come from the bolus fetch and carb intakes from the food fetch. The two counts
    /// differ, so reporting one type's batch under the other's key cannot pass, and the published
    /// payloads are checked as well so a swap beneath the counting cannot pass either.
    /// </summary>
    /// <summary>
    /// A scheduled run for a tenant who switched every data type off has nothing to fetch, so it
    /// succeeds although the password is out of date, calls nothing at Tidepool and reads no resume point.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_EveryDataTypeOff_SucceedsWithoutAVendorCallOrAResumePoint()
    {
        var handler = new TidepoolFakeHandler { LoginSucceeds = false };
        var fixture = new ServiceFixture(
            handler,
            withPublisher: true,
            config: new TidepoolConnectorConfiguration
            {
                Username = "user@example.com",
                Password = "secret",
                SyncGlucose = false,
                SyncManualBG = false,
                SyncBoluses = false,
                SyncCarbIntake = false,
            });

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        handler.DataCalls.Should().Be(0);
        fixture.Glucose.VerifyNoOtherCalls();
        fixture.Treatments.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SyncDataAsync_RecordsEachTreatmentTypeUnderItsOwnKey()
    {
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """
                [
                  { "id": "b1", "time": "2026-01-01T08:00:00Z", "normal": 1.5 },
                  { "id": "b2", "time": "2026-01-01T09:00:00Z", "normal": 2.5 },
                  { "id": "b3", "time": "2026-01-01T10:00:00Z", "normal": 3.5 }
                ]
                """,
            FoodJson = """
                [
                  { "id": "f1", "time": "2026-01-01T12:00:00Z",
                    "nutrition": { "carbohydrate": { "net": 40 } } }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Boluses] = 3,
            [SyncDataType.CarbIntake] = 1,
        });
        fixture.PublishedBoluses.Should().HaveCount(3);
        fixture.PublishedCarbIntakes.Should().ContainSingle()
            .Which.Carbs.Should().Be(40);
    }

    /// <summary>
    /// The time is the UTC <c>time</c>, never the sensor's own wall clock in <c>deviceTime</c>,
    /// and Tidepool sends no trend.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_StoresASensorReadingAtItsUtcTime()
    {
        var store = new StoringConnectorPublisher();
        var handler = new TidepoolFakeHandler
        {
            BgJson = """
                [{ "id": "g1", "type": "cbg", "time": "2026-03-01T08:00:00Z", "deviceTime": "2026-03-01T03:00:00",
                   "units": "mg/dL", "value": 120 }]
                """,
        };
        var fixture = new ServiceFixture(handler, publisher: store);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        store.Stored.Values.OfType<SensorGlucose>().Should().ContainSingle().Which.Should().Match<SensorGlucose>(sg =>
            sg.Mgdl == 120 && sg.Direction == null && sg.Timestamp == new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc));
        handler.DataQueries.Should().ContainSingle().Which.Should().Contain("type=cbg&");
    }

    [Fact]
    public async Task SyncDataAsync_StoresEachReadingUnderItsOwnId_FromTheUnitItNames()
    {
        var store = new StoringConnectorPublisher();
        var handler = new TidepoolFakeHandler
        {
            BgJson = """
                [
                  { "id": "g1", "type": "cbg", "time": "2026-03-01T08:00:00Z", "units": "mmol/L", "value": 10 },
                  { "id": "g2", "type": "cbg", "time": "2026-03-01T08:05:00Z", "units": "mg/dL", "value": 120 }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, publisher: store);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        var stored = store.Stored.Values.OfType<SensorGlucose>().ToDictionary(sg => sg.LegacyId!, sg => sg.Mgdl);
        stored.Keys.Should().BeEquivalentTo("tidepool_g1", "tidepool_g2");
        stored["tidepool_g1"].Should().BeApproximately(180, 1);
        stored["tidepool_g2"].Should().Be(120);
    }

    /// <summary>The dose is what was delivered, both parts of it, and never the amount that was programmed.</summary>
    [Theory]
    [InlineData("""{ "subType": "normal", "normal": 1.5 }""", 1.5, BolusType.Normal, null)]
    [InlineData("""{ "subType": "square", "extended": 3, "duration": 5400000 }""", 3, BolusType.Square, 90)]
    [InlineData("""{ "normal": 0, "extended": 3, "duration": 5400000 }""", 3, BolusType.Square, 90)]
    [InlineData("""{ "subType": "dual/square", "normal": 2, "extended": 3, "duration": 5400000 }""", 5, BolusType.Dual, 90)]
    [InlineData(
        """{ "subType": "dual/square", "normal": 2, "extended": 0, "expectedExtended": 3, "duration": 0, "expectedDuration": 5400000 }""",
        2, BolusType.Dual, 0)]
    public async Task SyncDataAsync_ReadsADeliveredBolus(string dose, double insulin, BolusType type, int? minutes)
    {
        var handler = new TidepoolFakeHandler
        {
            BolusJson = $$"""[{ "id": "b1", "time": "2026-03-01T08:00:00Z", {{dose.TrimStart('{')}}]""",
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses] }, fixture.Config, CancellationToken.None);

        var bolus = fixture.PublishedBoluses.Should().ContainSingle().Subject;
        bolus.Insulin.Should().Be(insulin);
        bolus.BolusType.Should().Be(type);
        bolus.Duration.Should().Be(minutes);
        bolus.Timestamp.Should().Be(new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task SyncDataAsync_ADoseOrFoodWithNoAmount_IsNotStored()
    {
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """[{ "id": "b1", "time": "2026-03-01T08:00:00Z", "subType": "normal", "normal": 0, "expectedNormal": 2 }]""",
            FoodJson = """
                [
                  { "id": "f1", "time": "2026-03-01T08:00:00Z", "nutrition": { "carbohydrate": { "net": 0, "units": "grams" } } },
                  { "id": "f2", "time": "2026-03-01T08:30:00Z" },
                  { "id": "f3", "time": "2026-03-01T09:00:00Z", "nutrition": { "carbohydrate": { "net": 40, "units": "grams" } } }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config, CancellationToken.None);

        fixture.PublishedBoluses.Should().BeEmpty();
        fixture.PublishedCarbIntakes.Should().ContainSingle().Which.Should().Match<CarbIntake>(c =>
            c.Carbs == 40 && c.Timestamp == new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>A body time with an offset binds as <see cref="DateTimeKind.Local"/>.</summary>
    [Fact]
    public async Task SyncDataAsync_ARange_AsksForEveryTypeBetweenItsTwoEndsInUtc()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                From = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc).ToLocalTime(),
                To = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc).ToLocalTime(),
            },
            fixture.Config, CancellationToken.None);

        handler.DataQueries.Should().HaveCount(4);
        handler.DataQueries.Where(q => !q.Contains("type=smbg", StringComparison.Ordinal)).Should().HaveCount(3).And.OnlyContain(q =>
            q.Contains("startDate=2026-02-01T00:00:00.0000000Z") && q.Contains("endDate=2026-02-03T00:00:00.0000000Z"));
        handler.DataQueries.Should().ContainSingle(q =>
            q.Contains("type=smbg&startDate=2026-01-31T23:40:00.0000000Z") && q.Contains("endDate=2026-02-03T00:20:00.0000000Z"),
            "a copy at an end of the range needs its original beside it");
    }

    [Fact]
    public async Task SyncDataAsync_GlucoseStaysUnavailable_FailsTheRunAfterEveryAttempt()
    {
        var handler = new TidepoolFakeHandler { DataStatus = HttpStatusCode.ServiceUnavailable };
        var fixture = new ServiceFixture(handler);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeFalse();
        handler.DataCalls.Should().Be(3);
    }

    [Fact]
    public async Task SyncDataAsync_StampsPublishedTreatmentsWithTheServiceClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """[{ "id": "b1", "time": "2026-03-01T08:00:00Z", "normal": 1.5 }]""",
            FoodJson = """
                [{ "id": "f1", "time": "2026-03-01T09:00:00Z", "nutrition": { "carbohydrate": { "net": 40 } } }]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        var now = clock.GetUtcNow().UtcDateTime;
        fixture.PublishedBoluses.Should().ContainSingle().Which.CreatedAt.Should().Be(now);
        fixture.PublishedCarbIntakes.Should().ContainSingle().Which.CreatedAt.Should().Be(now);
    }

    /// <summary>
    /// The store skips a record whose legacy id a stored row carries, so a second sync of the same
    /// vendor data stores nothing new only while every record keeps its legacy id.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSameData_PublishesUnderTheSameLegacyIds()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """[{ "id": "b1", "time": "2026-03-01T08:00:00Z", "normal": 1.5 }]""",
            FoodJson = """
                [{ "id": "f1", "time": "2026-03-01T09:00:00Z", "nutrition": { "carbohydrate": { "net": 40 } } }]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        var request = new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] };

        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);
        var stored = fixture.PublishedBoluses.Select(b => b.LegacyId)
            .Concat(fixture.PublishedCarbIntakes.Select(c => c.LegacyId)).ToHashSet();
        var firstIds = fixture.PublishedBoluses.Select(b => b.Id).ToList();
        fixture.PublishedBoluses.Clear();
        fixture.PublishedCarbIntakes.Clear();

        clock.Advance(TimeSpan.FromMinutes(5));
        await fixture.Service.SyncDataAsync(request, fixture.Config, CancellationToken.None);

        stored.Should().BeEquivalentTo(["tidepool_b1", "tidepool_f1"]);
        fixture.PublishedBoluses.Select(b => b.LegacyId)
            .Concat(fixture.PublishedCarbIntakes.Select(c => c.LegacyId))
            .Should().OnlyContain(id => stored.Contains(id!));
        fixture.PublishedBoluses.Select(b => b.Id).Should().NotIntersectWith(firstIds);
        fixture.PublishedBoluses.Should().OnlyContain(b => b.DataSource == DataSources.TidepoolConnector);
    }

    /// <summary>
    /// Every data request being rejected must not be reported as a window that held nothing. The
    /// fetch returns null rather than throwing, so without a guard the mapper yields empty lists
    /// and the sync card states — in green — that Tidepool was reached and had no insulin or carbs.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenEveryDataFetchIsRejected_ReportsFailureAndRecordsNoCounts()
    {
        var fixture = new ServiceFixture(
            new TidepoolFakeHandler { DataStatus = HttpStatusCode.NotFound }, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake],
            },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeFalse("a sync whose every request was rejected has not succeeded");
        result.Errors.Should().BeEquivalentTo(
            ["Failed to fetch Glucose", "Failed to fetch Boluses", "Failed to fetch CarbIntake"]);
        result.ItemsSynced.Should().BeEmpty(
            "a type the sync could not check must stay unreported rather than claim a zero");
    }

    /// <summary>
    /// The two collections are fetched concurrently with independent retry budgets, so one coming
    /// back while the other is rejected is ordinary. The type whose fetch failed goes unreported;
    /// the one that answered is still counted, because a single combined guard would throw away a
    /// batch the sync did retrieve.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenOnlyTheBolusFetchIsRejected_LeavesBolusesUnreported()
    {
        var handler = new TidepoolFakeHandler
        {
            BolusStatus = HttpStatusCode.NotFound,
            FoodJson = """
                [
                  { "id": "f1", "time": "2026-01-01T12:00:00Z",
                    "nutrition": { "carbohydrate": { "net": 40 } } }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().BeEquivalentTo(["Failed to fetch Boluses"]);
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.CarbIntake] = 1,
        }, "a rejected bolus fetch must not report a bolus count, and must not cost the carbs");
    }

    /// <summary>The mirror of the bolus case, so neither type can be guarded on the other fetch.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenOnlyTheFoodFetchIsRejected_LeavesCarbIntakeUnreported()
    {
        var handler = new TidepoolFakeHandler
        {
            FoodStatus = HttpStatusCode.NotFound,
            BolusJson = """
                [
                  { "id": "b1", "time": "2026-01-01T08:00:00Z", "normal": 1.5 },
                  { "id": "b2", "time": "2026-01-01T09:00:00Z", "normal": 2.5 },
                  { "id": "b3", "time": "2026-01-01T10:00:00Z", "normal": 3.5 }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().BeEquivalentTo(["Failed to fetch CarbIntake"]);
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.Boluses] = 3,
        });
    }

    /// <summary>
    /// The bolus fetch is issued even with boluses switched off, because the carb correlation needs
    /// it. Its failure must not fail the run: a failed run withholds the last-successful-sync stamp
    /// and shows a red connector, so a tenant whose enabled types all synced would be told — stickily
    /// — that their connector is broken.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenAnInactiveTypesFetchIsRejected_StillReportsSuccess()
    {
        var handler = new TidepoolFakeHandler
        {
            BolusStatus = HttpStatusCode.NotFound,
            FoodJson = """
                [
                  { "id": "f1", "time": "2026-01-01T12:00:00Z",
                    "nutrition": { "carbohydrate": { "net": 40 } } }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, config: new TidepoolConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            SyncBoluses = false,
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeTrue("no type the tenant enabled failed to sync");
        result.Errors.Should().BeEmpty();
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.CarbIntake] = 1,
        });
    }

    /// <summary>
    /// A bolus fetch Tidepool refuses on a new session as well is reported as no access, once, and
    /// still does not cost the carbs the food fetch brought back.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheBolusFetchIsRefusedTwice_ReportsNoAccessAndKeepsTheCarbs()
    {
        var handler = new TidepoolFakeHandler
        {
            BolusStatus = HttpStatusCode.Forbidden,
            FoodJson = """
                [
                  { "id": "f1", "time": "2026-01-01T12:00:00Z",
                    "nutrition": { "carbohydrate": { "net": 40 } } }
                ]
                """,
        };
        var fixture = new ServiceFixture(handler, withPublisher: true);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should()
            .StartWith("Tidepool accepted the sign-in but refused access to the data.");
        result.ItemsSynced.Should().BeEquivalentTo(new Dictionary<SyncDataType, int>
        {
            [SyncDataType.CarbIntake] = 1,
        });
    }

    /// <summary>A refusal of the bolus fetch made only for the carb correlation fails nothing.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenAnInactiveTypesFetchIsRefusedTwice_StillReportsSuccess()
    {
        var handler = new TidepoolFakeHandler { BolusStatus = HttpStatusCode.Forbidden };
        var fixture = new ServiceFixture(handler, withPublisher: true, config: new TidepoolConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            SyncBoluses = false,
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake] },
            fixture.Config,
            CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
    }

    private static readonly DateTime Noon = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string StartOf(DateTime start) => $"startDate={start:yyyy-MM-ddTHH:mm:ss}.0000000Z";

    /// <summary>
    /// The start each type of the newest run was first asked from, without the finger sticks. A run reads the new glucose
    /// first, then the new finger sticks.
    /// </summary>
    private static Dictionary<string, string> StartsOf(TidepoolFakeHandler handler) =>
        ReadsOf(handler).Take(4).Where(read => read.Key != "meter").ToDictionary();

    /// <summary>The starts the newest run read the look-back from, after its first read of each type; empty when it did not.</summary>
    private static Dictionary<string, string> LookBackOf(TidepoolFakeHandler handler) => ReadsOf(handler).Skip(4).ToDictionary();

    private static IEnumerable<KeyValuePair<string, string>> ReadsOf(TidepoolFakeHandler handler) => handler.DataQueries
        .Skip(handler.FirstOfNewestRun)
        .Select((query, index) => KeyValuePair.Create(
            query.Contains("type=bolus", StringComparison.Ordinal) ? "bolus"
                : query.Contains("type=food", StringComparison.Ordinal) ? "food"
                : query.Contains("type=smbg", StringComparison.Ordinal) ? "meter"
                : index > 0 ? "sensor" : "glucose",
            query.Split('&').SingleOrDefault(part => part.StartsWith("startDate=", StringComparison.Ordinal)) ?? ""));

    /// <summary>Where a read of the finger sticks from <paramref name="start"/> begins.</summary>
    private static string MeterStartOf(DateTime start) => StartOf(start.AddMinutes(-20));

    private static InMemoryConnectorStateStore LookedBack(DateTime at) => new()
    {
        Resume =
        {
            [TidepoolConstants.LookBackReadStamp(SyncDataType.Boluses)] = at,
            [TidepoolConstants.LookBackReadStamp(SyncDataType.CarbIntake)] = at,
            [TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG)] = Noon,
            [TidepoolConstants.FingerStickHistoryReadStamp] = Noon,
            [TidepoolConstants.SensorLookBackReadStamp] = Noon,
        },
    };

    /// <summary>
    /// Each type is read from its own newest record less the overlap, so glucose stored up to now does
    /// not move the start of boluses that were never read past them. The last six hours are read in any case.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScheduledSync_ReadsEachTypeFromItsOwnNewestRecord(bool backgroundEntryPoint)
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, state: LookedBack(Noon));
        fixture.Newest[SyncDataType.Glucose] = Noon.AddMinutes(-2);
        fixture.Newest[SyncDataType.Boluses] = Noon.AddHours(-9);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddHours(-3);

        if (backgroundEntryPoint)
            await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        else
            await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None);

        StartsOf(handler).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["glucose"] = StartOf(Noon.AddMinutes(-7)),
            ["bolus"] = StartOf(Noon.AddHours(-9).AddMinutes(-5)),
            ["food"] = StartOf(Noon.AddHours(-6)),
        });
    }

    [Fact]
    public async Task AFirstScheduledSync_ReadsEachTypeFromTheInitialFloor()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon));

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        StartsOf(handler).Values.Should().HaveCount(3).And.OnlyContain(start => start == StartOf(Noon.AddMonths(-6)));
    }

    /// <summary>
    /// A bolus read that failed stored nothing, so the next run asks for the same boluses although the
    /// first run stored glucose, and a carb entry, that are newer.
    /// </summary>
    [Fact]
    public async Task ABolusReadThatFailed_IsAskedForAgainOnTheNextRun()
    {
        var handler = new TidepoolFakeHandler { BolusStatus = HttpStatusCode.NotFound };
        var state = LookedBack(Noon);
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: state);
        fixture.Newest[SyncDataType.Glucose] = Noon.AddHours(-6);
        fixture.Newest[SyncDataType.Boluses] = Noon.AddHours(-6);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddHours(-6);

        var failed = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        fixture.Newest[SyncDataType.Glucose] = Noon.AddMinutes(-2);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddMinutes(-2);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        failed.Success.Should().BeFalse();
        StartsOf(handler)["bolus"].Should().Be(StartOf(Noon.AddHours(-6).AddMinutes(-5)));
    }

    /// <summary>
    /// A pump uploaded late holds doses and finger-stick readings older than the newest stored ones, below
    /// every resume point. A run reads the look-back for them once per interval, after the new doses.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncs_ReadTheLookBackOncePerInterval()
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """[{"id":"late","time":"2026-02-20T08:00:00.000Z","normal":4.5}]""",
            MeterJson = """[{"id":"stick","type":"smbg","time":"2026-02-20T08:00:00.000Z","units":"mg/dL","value":151}]""",
        };
        var state = new InMemoryConnectorStateStore
        {
            Resume =
            {
                [TidepoolConstants.SensorLookBackReadStamp] = Noon,
                [TidepoolConstants.FingerStickHistoryReadStamp] = Noon.AddDays(-1),
            },
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, state: state);
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.CarbIntake })
            fixture.Newest[type] = Noon.AddMinutes(-2);
        Dictionary<string, string> All(DateTime start) =>
            new() { ["bolus"] = StartOf(start), ["food"] = StartOf(start), ["meter"] = MeterStartOf(start) };

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        StartsOf(handler).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["glucose"] = StartOf(Noon.AddMinutes(-7)),
            ["bolus"] = StartOf(Noon.AddHours(-6)),
            ["food"] = StartOf(Noon.AddHours(-6)),
        });
        LookBackOf(handler).Should().BeEquivalentTo(All(Noon.AddDays(-30)));
        fixture.PublishedBoluses[^1].LegacyId.Should().Be("tidepool_late");
        fixture.PublishedChecks.Should().ContainSingle().Which.Should()
            .Match<BGCheck>(check => check.LegacyId == "tidepool_stick" && check.Mgdl == 151);
        fixture.PublishedGlucose.Should().BeEmpty();

        clock.Advance(TidepoolConstants.LookBackInterval - TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().BeEmpty();

        clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().BeEquivalentTo(All(Noon.AddDays(-30) + TidepoolConstants.LookBackInterval));
    }

    /// <summary>
    /// A look-back that fails, every time, keeps back no new dose: each run still reads and saves from the
    /// resume points, and the look-back is tried again only after its retry interval.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALookBackThatFails_KeepsBackNoNewDose_AndWaitsForItsRetry(bool carbsToo)
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler
        {
            BolusJson = """[{"id":"new","time":"2026-03-01T11:59:00.000Z","normal":4.5}]""",
            Refuses = query => query.Contains(StartOf(Noon.AddDays(-30))[..20], StringComparison.Ordinal),
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        fixture.Newest[SyncDataType.Boluses] = fixture.Newest[SyncDataType.CarbIntake] = Noon.AddMinutes(-2);
        fixture.Config.SyncCarbIntake = carbsToo;

        var failed = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        failed.Success.Should().BeFalse();
        fixture.PublishedBoluses.Should().ContainSingle().Which.LegacyId.Should().Be("tidepool_new");

        clock.Advance(TidepoolConstants.LookBackRetryInterval - TimeSpan.FromMinutes(1));
        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();
        LookBackOf(handler).Should().BeEmpty();
        fixture.PublishedBoluses.Should().HaveCount(2);

        clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().HaveCount(2);
    }

    /// <summary>
    /// The look-back of finger-stick readings is tried again only after its retry interval, and counts as
    /// read once its readings are saved.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMeterLookBackThatFails_WaitsForItsRetry(bool fetchFails)
    {
        var clock = new FakeTimeProvider(Noon);
        var failing = true;
        var handler = new TidepoolFakeHandler
        {
            MeterJson = """[{"id":"stick","type":"smbg","time":"2026-02-20T08:00:00.000Z","units":"mg/dL","value":151}]""",
            Refuses = query => failing && fetchFails && query.Contains(MeterStartOf(Noon.AddDays(-30)), StringComparison.Ordinal),
        };
        var state = LookedBack(Noon);
        state.Resume.Remove(TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG));
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, state: state) { ChecksLand = () => !failing };
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.CarbIntake })
            fixture.Newest[type] = Noon.AddMinutes(-2);

        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeFalse();
        LookBackOf(handler).Keys.Should().Equal("meter");

        failing = false;
        clock.Advance(TidepoolConstants.LookBackRetryInterval - TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().BeEmpty();

        clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Keys.Should().Equal("meter");

        clock.Advance(TidepoolConstants.LookBackRetryInterval);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().BeEmpty("the readings are saved");
    }

    private static string Cbg(DateTime at, string device = "pump") =>
        $$"""{"id":"{{device}}-{{at:ddHHmm}}","type":"cbg","deviceId":"{{device}}","time":"{{at:yyyy-MM-ddTHH:mm:ss}}.000Z","units":"mg/dL","value":120}""";

    private static string Answer(params IEnumerable<string> readings) => $"[{string.Join(',', readings)}]";

    /// <summary>A run at noon whose resume points are at noon, and which owes the look-back of sensor glucose only.</summary>
    private static ServiceFixture OwingTheSensorLookBack(
        TidepoolFakeHandler handler, FakeTimeProvider clock, Func<bool>? lands = null)
    {
        var state = LookedBack(Noon);
        state.Resume.Remove(TidepoolConstants.SensorLookBackReadStamp);
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, state: state)
        {
            GlucoseLands = lands ?? (() => true),
        };
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake })
            fixture.Newest[type] = Noon.AddMinutes(-2);
        return fixture;
    }

    /// <summary>
    /// The sensor glucose of a pump uploaded late is older than the newest stored reading. It is asked for once a day,
    /// up to where the first read of the run began.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncs_ReadTheSensorGlucoseOfTheLookBackOnceADay()
    {
        var clock = new FakeTimeProvider(Noon);
        var night = Noon.AddDays(-20);
        var handler = new TidepoolFakeHandler { SensorJson = Answer(Cbg(night), Cbg(night.AddMinutes(5)), Cbg(night.AddMinutes(10))) };
        var fixture = OwingTheSensorLookBack(handler, clock);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().Equal(new Dictionary<string, string> { ["sensor"] = StartOf(Noon.AddDays(-30)) });
        handler.DataQueries[^1].Should().Contain("endDate=2026-03-01T11:53:00.0000000Z");
        fixture.PublishedGlucose.Select(reading => reading.Timestamp)
            .Should().Equal(night, night.AddMinutes(5), night.AddMinutes(10));

        clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().NotContainKey("sensor");

        clock.Advance(TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler)["sensor"].Should().Be(StartOf(Noon.AddDays(-29)));
    }

    /// <summary>
    /// A late reading fills a gap only: one within 5 minutes of a held reading, on either side, is left out, and so is
    /// one that a held reading just outside the answer is near.
    /// </summary>
    [Fact]
    public async Task ALateSensorReading_IsStoredOnlyWhereNoneIsNear()
    {
        var night = Noon.AddDays(-3);
        var handler = new TidepoolFakeHandler
        {
            SensorJson = Answer(new[] { 0, 5, 10, 15, 20, 25, 30 }.Select(minutes => Cbg(night.AddMinutes(minutes)))),
        };
        var fixture = OwingTheSensorLookBack(handler, new FakeTimeProvider(Noon));
        fixture.HeldGlucose.AddRange([night.AddMinutes(35), night.AddMinutes(5), night.AddMinutes(-2), night.AddDays(-1)]);

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        fixture.PublishedGlucose.Select(reading => reading.Timestamp)
            .Should().Equal(night.AddMinutes(15), night.AddMinutes(20), night.AddMinutes(25));
    }

    /// <summary>
    /// A whole month can arrive at once, so only its last day is announced and written back, and goes first.
    /// </summary>
    [Fact]
    public async Task LateSensorReadings_AreLiveForTheLastDayOnly()
    {
        DateTime old = Noon.AddDays(-1).AddMinutes(-1), recent = Noon.AddDays(-1);
        var handler = new TidepoolFakeHandler { SensorJson = Answer(Cbg(old), Cbg(recent)) };
        var fixture = OwingTheSensorLookBack(handler, new FakeTimeProvider(Noon));

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        fixture.GlucoseOrigins.Should().Equal((recent, WriteOrigin.Live), (old, WriteOrigin.Backfill));
    }

    /// <summary>Only the look-back of sensor glucose leaves out readings: a new one is 5 minutes from the newest stored one.</summary>
    [Fact]
    public async Task ANewReading_IsStoredBesideAHeldReading()
    {
        var handler = new TidepoolFakeHandler
        {
            BgJson = Answer(Cbg(Noon)),
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: LookedBack(Noon));
        fixture.Newest[SyncDataType.Glucose] = Noon.AddMinutes(-5);
        fixture.HeldGlucose.Add(Noon.AddMinutes(-5));

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        fixture.PublishedGlucose.Select(reading => reading.Timestamp).Should().Equal(Noon);
    }

    /// <summary>
    /// A pump and a receiver that followed one sensor are both uploaded late: the one with more readings is stored, and
    /// the other only where the first has none.
    /// </summary>
    [Fact]
    public async Task TwoLateDevicesOfOneSensor_AreStoredAsOneLine()
    {
        var night = Noon.AddDays(-3);
        var handler = new TidepoolFakeHandler
        {
            SensorJson = Answer(
                new[] { 2, 7, 32 }.Select(minutes => Cbg(night.AddMinutes(minutes), "receiver"))
                    .Concat(new[] { 0, 5, 10, 15 }.Select(minutes => Cbg(night.AddMinutes(minutes))))),
        };
        var fixture = OwingTheSensorLookBack(handler, new FakeTimeProvider(Noon));

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        fixture.PublishedGlucose.Select(reading => (reading.Timestamp - night).TotalMinutes)
            .Should().BeEquivalentTo([0d, 5, 10, 15, 32]);
    }

    /// <summary>The look-back of sensor glucose waits for its retry after a failure, and counts once its readings are saved.</summary>
    [Theory]
    [InlineData("fetch")]
    [InlineData("stored")]
    [InlineData("save")]
    public async Task ASensorLookBackThatFails_WaitsForItsRetry(string fault)
    {
        var clock = new FakeTimeProvider(Noon);
        var failing = true;
        var handler = new TidepoolFakeHandler
        {
            SensorJson = Answer(Cbg(Noon.AddDays(-3))),
            Refuses = query => failing && fault == "fetch" && query.Contains("type=cbg&", StringComparison.Ordinal) && query.Contains("endDate=", StringComparison.Ordinal),
        };
        var fixture = OwingTheSensorLookBack(handler, clock, () => !(failing && fault == "save"));
        if (fault == "stored")
            fixture.Glucose
                .Setup(p => p.GetHeldSensorGlucoseTimesAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns(() => failing
                    ? Task.FromException<IReadOnlyList<DateTime>>(new HttpRequestException("store down"))
                    : Task.FromResult<IReadOnlyList<DateTime>>([]));

        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeFalse();
        LookBackOf(handler).Keys.Should().Equal("sensor");

        failing = false;
        clock.Advance(TidepoolConstants.LookBackRetryInterval - TimeSpan.FromMinutes(1));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().BeEmpty();

        clock.Advance(TimeSpan.FromMinutes(1));
        (await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None)).Success.Should().BeTrue();
        LookBackOf(handler).Keys.Should().Equal("sensor");
        fixture.PublishedGlucose[^1].Timestamp.Should().Be(Noon.AddDays(-3));

        clock.Advance(TidepoolConstants.LookBackRetryInterval);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        LookBackOf(handler).Should().NotContainKey("sensor", "the readings are saved");
    }

    /// <summary>A reset makes the look-backs of the type it reads again due, and no other.</summary>
    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.ManualBG)]
    [InlineData(SyncDataType.Boluses)]
    public async Task AReset_MakesTheLookBacksOfItsTypeDue(SyncDataType type)
    {
        var state = LookedBack(Noon);
        string[] ofGlucose = [TidepoolConstants.SensorLookBackReadStamp, TidepoolConstants.SensorLookBackAttemptStamp];
        string[] ofSticks =
        [
            TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG), TidepoolConstants.LookBackAttemptStamp(SyncDataType.ManualBG),
            TidepoolConstants.FingerStickHistoryReadStamp, TidepoolConstants.FingerStickHistoryAttemptStamp,
        ];
        string[] stamps = [.. ofGlucose, .. ofSticks];
        foreach (var stamp in stamps)
            state.Resume[stamp] = Noon;
        var fixture = new ServiceFixture(
            new TidepoolFakeHandler(), withPublisher: true, clock: new FakeTimeProvider(Noon), state: state);

        await fixture.Service.SyncDataAsync(
            SyncRequest.Reset(Noon.AddDays(-1), Noon, [type]), fixture.Config, CancellationToken.None);

        state.Resume.Keys.Intersect(stamps).Should().BeEquivalentTo(
            type switch { SyncDataType.Glucose => ofSticks, SyncDataType.ManualBG => ofGlucose, _ => stamps });
    }

    /// <summary>One look-back of glucose that fails does not stop the other.</summary>
    [Fact]
    public async Task AMeterLookBackThatFails_LeavesTheSensorLookBack()
    {
        var handler = new TidepoolFakeHandler { Refuses = query => query.Contains("type=smbg", StringComparison.Ordinal) };
        var state = LookedBack(Noon);
        state.Resume.Remove(TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG));
        state.Resume.Remove(TidepoolConstants.SensorLookBackReadStamp);
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: state);
        fixture.Newest[SyncDataType.Glucose] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        state.Resume.Should().ContainKey(TidepoolConstants.SensorLookBackReadStamp)
            .And.NotContainKey(TidepoolConstants.LookBackReadStamp(SyncDataType.ManualBG));
    }

    [Fact]
    public async Task AReset_LooksBackAgainOnTheNextScheduledRun()
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake })
            fixture.Newest[type] = Noon.AddMinutes(-2);
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(10));
        await fixture.Service.SyncDataAsync(
            SyncRequest.Reset(null, Noon.AddMinutes(10), [SyncDataType.Boluses]), fixture.Config, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        LookBackOf(handler)["bolus"].Should().Be(StartOf(Noon.AddMinutes(15).AddDays(-30)));
    }

    /// <summary>
    /// An account that never logs food, or never a bolus, has no resume point for that type. Its first run reads
    /// six months, of both types so that a meal finds its dose, and later runs go on from the last look-back.
    /// </summary>
    [Theory]
    [InlineData(SyncDataType.Boluses, "bolus", "food")]
    [InlineData(SyncDataType.CarbIntake, "food", "bolus")]
    public async Task ATypeWithNothingStored_IsReadFromTheInitialFloorOnlyOnce(
        SyncDataType stored, string storedRead, string otherRead)
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        fixture.Newest[stored] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        StartsOf(handler)[otherRead].Should().Be(StartOf(Noon.AddMonths(-6)));
        StartsOf(handler)[storedRead].Should().Be(StartOf(Noon.AddMonths(-6)));
        LookBackOf(handler).Keys.Should().Equal(["meter"], "the first read covered the treatments");

        clock.Advance(TimeSpan.FromMinutes(5));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        StartsOf(handler)[otherRead].Should().Be(StartOf(Noon.AddMinutes(5).AddHours(-6)));
        StartsOf(handler)[storedRead].Should().Be(StartOf(Noon.AddMinutes(5).AddHours(-6)));
    }

    /// <summary>When that first read fails, the runs until its retry still read new boluses from their own point.</summary>
    [Fact]
    public async Task AFirstReadThatFails_LeavesTheNextRunsTheirOwnStarts()
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler { BolusStatus = HttpStatusCode.NotFound };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        fixture.Newest[SyncDataType.Boluses] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        StartsOf(handler)["bolus"].Should().Be(StartOf(Noon.AddMinutes(5).AddHours(-6)));
    }

    /// <summary>A type stored up to a point below the look-back is still read from that point.</summary>
    [Fact]
    public async Task TheLookBack_DoesNotNarrowAnOlderResumePoint()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon));
        fixture.Newest[SyncDataType.Boluses] = Noon.AddDays(-60);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        StartsOf(handler)["bolus"].Should().Be(StartOf(Noon.AddDays(-60).AddMinutes(-5)));
    }

    public enum LookBackFault { None, BolusFetch, FoodFetch, BolusSave, CarbSave, GlucoseFetch }

    /// <summary>
    /// The look-back of a type counts as read once its records are saved. The failure of a type leaves the
    /// record of the other as it is, and one of glucose touches neither.
    /// </summary>
    [Theory]
    [InlineData(LookBackFault.None, true, true)]
    [InlineData(LookBackFault.GlucoseFetch, true, true)]
    [InlineData(LookBackFault.BolusFetch, false, true)]
    [InlineData(LookBackFault.BolusSave, false, true)]
    [InlineData(LookBackFault.FoodFetch, true, false)]
    [InlineData(LookBackFault.CarbSave, true, false)]
    public async Task TheLookBackOfAType_IsRecordedOnlyOnceItsRecordsAreSaved(LookBackFault fault, bool boluses, bool carbs)
    {
        var state = new InMemoryConnectorStateStore();
        var handler = new TidepoolFakeHandler
        {
            DataStatus = fault == LookBackFault.GlucoseFetch ? HttpStatusCode.NotFound : HttpStatusCode.OK,
            BolusStatus = fault == LookBackFault.BolusFetch ? HttpStatusCode.NotFound : HttpStatusCode.OK,
            FoodStatus = fault == LookBackFault.FoodFetch ? HttpStatusCode.NotFound : HttpStatusCode.OK,
            BolusJson = """[{"id":"b","time":"2026-02-28T08:00:00.000Z","normal":4.5}]""",
            FoodJson = """[{"id":"f","time":"2026-02-28T09:00:00.000Z","nutrition":{"carbohydrate":{"net":30}}}]""",
        };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: state)
        {
            BolusesLand = fault != LookBackFault.BolusSave,
            CarbsLand = fault != LookBackFault.CarbSave,
        };

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().Be(fault == LookBackFault.None, string.Join("; ", result.Errors));
        state.Resume.ContainsKey(TidepoolConstants.LookBackReadStamp(SyncDataType.Boluses)).Should().Be(boluses);
        state.Resume.ContainsKey(TidepoolConstants.LookBackReadStamp(SyncDataType.CarbIntake)).Should().Be(carbs);
    }

    /// <summary>An account whose food read is refused each time still gets the doses of a pump uploaded late.</summary>
    [Fact]
    public async Task ATypeThatAlwaysFails_DoesNotStopTheLookBackOfTheOther()
    {
        var handler = new TidepoolFakeHandler { FoodStatus = HttpStatusCode.NotFound };
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: LookedBack(Noon.AddHours(-3)));
        fixture.Newest[SyncDataType.Boluses] = fixture.Newest[SyncDataType.CarbIntake] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        LookBackOf(handler)["bolus"].Should().Be(StartOf(Noon.AddDays(-30)));
    }

    /// <summary>
    /// The look-back of boluses says nothing about carbs that were switched off, so carbs switched on
    /// later are read from the initial floor.
    /// </summary>
    [Fact]
    public async Task ATypeSwitchedOnLater_IsReadFromTheInitialFloor()
    {
        var clock = new FakeTimeProvider(Noon);
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock);
        fixture.Newest[SyncDataType.Boluses] = Noon.AddMinutes(-2);
        fixture.Config.SyncCarbIntake = false;
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        fixture.Config.SyncCarbIntake = true;
        clock.Advance(TimeSpan.FromMinutes(5));
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        StartsOf(handler)["food"].Should().Be(StartOf(Noon.AddMinutes(5).AddMonths(-6)));
    }

    /// <summary>
    /// The look-back ends at the later of the two starts of the run's first read, so no new dose is counted
    /// twice and none between the two starts is left out.
    /// </summary>
    [Fact]
    public async Task TheLookBack_EndsAtTheLaterStartOfTheFirstRead()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(
            handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: LookedBack(Noon.AddHours(-3)));
        fixture.Newest[SyncDataType.Boluses] = Noon.AddHours(-12);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddHours(-8);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        handler.DataQueries.Take(4).Should().OnlyContain(query => !query.Contains("endDate="));
        LookBackOf(handler).Keys.Should().BeEquivalentTo("bolus", "food");
        handler.DataQueries.Skip(4).Should().HaveCount(2)
            .And.OnlyContain(query => query.Contains("endDate=2026-03-01T03:55:00.0000000Z"));
    }

    /// <summary>A range is answered as asked, and does not count as the look-back.</summary>
    [Fact]
    public async Task ARange_ReadsNoLookBack()
    {
        var state = new InMemoryConnectorStateStore();
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: state);
        foreach (var type in new[] { SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake })
            fixture.Newest[type] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Noon.AddDays(-2), To = Noon }, fixture.Config, CancellationToken.None);

        StartsOf(handler).Values.Should().OnlyContain(start => start == StartOf(Noon.AddDays(-2)));
        state.Resume.Should().BeEmpty();
        LookBackOf(handler).Should().BeEmpty();
    }

    /// <summary>
    /// A sync a person starts later than the newest stored records moves the resume points past what lies
    /// between, so it reads that too. The treatments are read in one window, which keeps meals with their doses.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASyncFromALaterTime_AlsoReadsWhatIsMissingBeforeIt(bool withEnd)
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: new FakeTimeProvider(Noon));
        fixture.Newest[SyncDataType.Glucose] = Noon.AddHours(-6);
        fixture.Newest[SyncDataType.Boluses] = Noon.AddDays(-60);
        fixture.Newest[SyncDataType.CarbIntake] = Noon.AddHours(-3);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Noon.AddHours(-1), To = withEnd ? Noon : null }, fixture.Config, CancellationToken.None);

        StartsOf(handler).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["glucose"] = StartOf(Noon.AddHours(-6).AddMinutes(-5)),
            ["bolus"] = StartOf(Noon.AddDays(-60).AddMinutes(-5)),
            ["food"] = StartOf(Noon.AddDays(-60).AddMinutes(-5)),
        });
    }

    /// <summary>An account that never logs food is not read from the first-sync start by every range.</summary>
    [Fact]
    public async Task ASyncFromALaterTime_ReadsATypeWithNothingStoredFromItsLastLookBack()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(
            handler, withPublisher: true, clock: new FakeTimeProvider(Noon), state: LookedBack(Noon.AddHours(-2)));
        fixture.Newest[SyncDataType.Glucose] = fixture.Newest[SyncDataType.Boluses] = Noon.AddMinutes(-2);

        await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Noon.AddHours(-1), To = Noon }, fixture.Config, CancellationToken.None);

        StartsOf(handler)["food"].Should().Be(StartOf(Noon.AddHours(-2).AddMinutes(-5)));
    }

    /// <summary>Tidepool serves its whole history to a query with no start date.</summary>
    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_AsksWithNoStartDate(string shape)
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true);

        await fixture.Service.SyncDataAsync(
            NoLowerBound.Request(shape, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc)),
            fixture.Config, CancellationToken.None);

        handler.DataQueries.Should().NotBeEmpty().And.OnlyContain(q => !q.Contains("startDate="));
    }

    /// <summary>Wires the connector service and a real token provider onto one fake handler.</summary>
    private sealed class ServiceFixture
    {
        internal TidepoolConnectorService Service { get; }
        internal TidepoolAuthTokenProvider TokenProvider { get; }
        internal TidepoolConnectorConfiguration Config { get; }
        internal List<Bolus> PublishedBoluses { get; } = [];
        internal List<CarbIntake> PublishedCarbIntakes { get; } = [];
        internal List<SensorGlucose> PublishedGlucose { get; } = [];
        internal List<BGCheck> PublishedChecks { get; } = [];
        internal List<(DateTime At, WriteOrigin Origin)> GlucoseOrigins { get; } = [];

        /// <summary>The newest stored record of each type.</summary>
        internal Dictionary<SyncDataType, DateTime> Newest { get; } = [];

        internal Mock<IGlucosePublisher> Glucose { get; } = new();
        internal Mock<ITreatmentPublisher> Treatments { get; } = new();
        internal bool BolusesLand { get; init; } = true;
        internal bool CarbsLand { get; init; } = true;
        internal Func<bool> GlucoseLands { get; init; } = () => true;
        internal Func<bool> ChecksLand { get; init; } = () => true;

        /// <summary>The times of the sensor readings that are stored, or that a person deleted.</summary>
        internal List<DateTime> HeldGlucose { get; } = [];

        internal ServiceFixture(
            TidepoolFakeHandler handler,
            bool withPublisher = false,
            TidepoolConnectorConfiguration? config = null,
            TimeProvider? clock = null,
            IRetryDelayStrategy? retryDelayStrategy = null,
            InMemoryConnectorStateStore? state = null,
            IConnectorPublisher? publisher = null)
        {
            Config = config ?? new TidepoolConnectorConfiguration
            {
                Username = "user@example.com",
                Password = "secret",
            };

            var tenantAccessor = ResolvedTenant.Accessor();

            var serverResolver = new ConnectorServerResolver<TidepoolConnectorConfiguration>(
                null, null, TidepoolFakeHandler.Host);

            TokenProvider = new TidepoolAuthTokenProvider(
                new HttpClient(handler),
                new ConnectorTokenCache(clock ?? TimeProvider.System),
                serverResolver,
                tenantAccessor,
                NullLogger<TidepoolAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                clock ?? TimeProvider.System);

            if (withPublisher)
            {
                Treatments
                    .Setup(p => p.PublishBolusesAsync(
                        It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<Bolus>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedBoluses.AddRange(batch))
                    .ReturnsAsync(() => BolusesLand);
                Treatments
                    .Setup(p => p.PublishBGChecksAsync(
                        It.IsAny<IEnumerable<BGCheck>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<BGCheck>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedChecks.AddRange(batch))
                    .ReturnsAsync(() => ChecksLand());
                Glucose
                    .Setup(p => p.GetHeldSensorGlucoseIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(HeldLegacyIds.None);
                Treatments
                    .Setup(p => p.PublishCarbIntakesAsync(
                        It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<CarbIntake>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedCarbIntakes.AddRange(batch))
                    .ReturnsAsync(() => CarbsLand);
                Treatments
                    .Setup(p => p.GetStoredBolusesAsync(
                        It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Dictionary<string, Bolus>());
                Treatments
                    .Setup(p => p.GetStoredBolusesAsync(
                        It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([]);
                Treatments
                    .Setup(p => p.GetDeletedCarbIntakesAsync(
                        It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([]);
                Treatments
                    .Setup(p => p.GetStoredCarbIntakesAsync(
                        It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([]);
                Treatments
                    .Setup(p => p.GetStoredCarbIntakesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Dictionary<string, CarbIntake>());
                Treatments
                    .Setup(p => p.GetLatestTreatmentTimestampAsync(
                        It.IsAny<SyncDataType>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((SyncDataType type, string _, DateTime _, CancellationToken _) =>
                        Newest.TryGetValue(type, out var at) ? at : null);
                Glucose
                    .Setup(p => p.PublishSensorGlucoseAsync(
                        It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                        (batch, _, origin, _) =>
                        {
                            PublishedGlucose.AddRange(batch);
                            GlucoseOrigins.AddRange(batch.Select(reading => (reading.Timestamp, origin)));
                        })
                    .ReturnsAsync(() => GlucoseLands());
                Glucose
                    .Setup(p => p.GetHeldSensorGlucoseTimesAsync(
                        "tidepool-connector", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((string _, DateTime from, DateTime to, CancellationToken _) =>
                        [.. HeldGlucose.Where(at => at >= from && at <= to)]);
                Glucose
                    .Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => Newest.TryGetValue(SyncDataType.Glucose, out var at) ? at : null);

                var mock = new Mock<IConnectorPublisher>();
                mock.Setup(p => p.IsAvailable).Returns(true);
                mock.Setup(p => p.Treatments).Returns(Treatments.Object);
                mock.Setup(p => p.Glucose).Returns(Glucose.Object);
                mock.Setup(p => p.State).Returns(state ?? new InMemoryConnectorStateStore());
                mock.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
                publisher = mock.Object;
            }

            Service = new TidepoolConnectorService(
                new HttpClient(handler),
                serverResolver,
                NullLogger<TidepoolConnectorService>.Instance,
                retryDelayStrategy ?? Mock.Of<IRetryDelayStrategy>(),
                TokenProvider,
                clock ?? TimeProvider.System,
                publisher);
        }
    }

    /// <summary>
    /// Serves Tidepool's Basic-auth login and the data collection for each requested type.
    /// A rejected login answers the way bad credentials do: a non-retryable 401.
    /// </summary>
    private sealed class TidepoolFakeHandler : HttpMessageHandler
    {
        internal const string Host = "api.tidepool.example";
        private const string UserId = "user-1";

        internal bool LoginSucceeds { get; init; } = true;

        internal HttpStatusCode LoginStatus { get; init; } = HttpStatusCode.Unauthorized;

        /// <summary>Status for the data endpoint. A 403 is a refused session: the connector signs in again once.</summary>
        internal HttpStatusCode DataStatus { get; init; } = HttpStatusCode.OK;

        /// <summary>Per-type overrides, so one collection can be rejected while the other answers.</summary>
        internal HttpStatusCode? BolusStatus { get; init; }

        internal HttpStatusCode? FoodStatus { get; init; }

        /// <summary>The queries answered 404 whatever their type.</summary>
        internal Func<string, bool> Refuses { get; init; } = _ => false;

        internal string BgJson { get; init; } = "[]";
        internal string BolusJson { get; init; } = "[]";
        internal string FoodJson { get; init; } = "[]";

        /// <summary>What a query for finger sticks is answered.</summary>
        internal string MeterJson { get; init; } = "[]";

        /// <summary>What a query for sensor glucose up to a time is answered, as the look-back asks.</summary>
        internal string SensorJson { get; init; } = "[]";

        internal int DataCalls { get; private set; }

        internal List<string> DataQueries { get; } = [];

        /// <summary>The first query of the newest run: sensor glucose, with the finger sticks right after it.</summary>
        internal int FirstOfNewestRun => Enumerable.Range(0, DataQueries.Count - 1).Last(i =>
            DataQueries[i].Contains("type=cbg", StringComparison.Ordinal)
            && DataQueries[i + 1].Contains("type=smbg", StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path == "/auth/login")
            {
                if (!LoginSucceeds)
                    return Task.FromResult(new HttpResponseMessage(LoginStatus)
                    {
                        Content = new StringContent(
                            """{"code":401,"reason":"No user matched the given details"}"""),
                    });

                var response = Json($$"""{"userid":"{{UserId}}"}""");
                response.Headers.Add(TidepoolConstants.Headers.SessionToken, "session-token");
                return Task.FromResult(response);
            }

            if (path == $"/data/{UserId}")
            {
                DataCalls++;
                var query = Uri.UnescapeDataString(request.RequestUri.Query);
                DataQueries.Add(query);
                var isBolus = query.Contains($"type={TidepoolConstants.DataTypes.Bolus}", StringComparison.Ordinal);
                var isFood = query.Contains($"type={TidepoolConstants.DataTypes.Food}", StringComparison.Ordinal);

                var status = (isBolus ? BolusStatus : isFood ? FoodStatus : null) ?? DataStatus;
                if (Refuses(query))
                    status = HttpStatusCode.NotFound;
                if (status != HttpStatusCode.OK)
                    return Task.FromResult(new HttpResponseMessage(status));

                if (isBolus)
                    return Task.FromResult(Json(BolusJson));
                if (isFood)
                    return Task.FromResult(Json(FoodJson));

                return Task.FromResult(Json(
                    query.Contains("type=smbg", StringComparison.Ordinal) ? MeterJson
                        : query.Contains("endDate=", StringComparison.Ordinal) ? SensorJson : BgJson));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>Withdraws the run partway through a delay, as a stopping host would.</summary>
    private sealed class CancellingRetryDelayStrategy(CancellationTokenSource cts) : IRetryDelayStrategy
    {
        public Task ApplyRetryDelayAsync(int attemptNumber, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingProgressReporter : ISyncProgressReporter
    {
        public List<SyncProgressEvent> Events { get; } = [];

        public Task ReportProgressAsync(SyncProgressEvent progress, CancellationToken ct = default)
        {
            Events.Add(progress);
            return Task.CompletedTask;
        }
    }
}
