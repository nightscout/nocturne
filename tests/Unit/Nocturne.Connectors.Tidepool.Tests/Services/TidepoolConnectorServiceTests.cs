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
    /// succeeds, calls nothing at Tidepool and reads no resume point.
    /// </summary>
    [Fact]
    public async Task ScheduledSync_EveryDataTypeOff_SucceedsWithoutAVendorCallOrAResumePoint()
    {
        var handler = new TidepoolFakeHandler();
        var glucose = new Mock<IGlucosePublisher>();
        var fixture = new ServiceFixture(
            handler,
            withPublisher: true,
            config: new TidepoolConnectorConfiguration
            {
                Username = "user@example.com",
                Password = "secret",
                SyncGlucose = false,
                SyncBoluses = false,
                SyncCarbIntake = false,
            },
            glucose: glucose.Object);

        var result = await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        handler.DataCalls.Should().Be(0);
        glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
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
        handler.DataQueries.Should().ContainSingle().Which.Should().Contain("type=cbg,smbg");
    }

    /// <summary>The dose is what was delivered, both parts of it, and never the amount that was programmed.</summary>
    [Theory]
    [InlineData("""{ "subType": "normal", "normal": 1.5 }""", 1.5, BolusType.Normal, null)]
    [InlineData("""{ "subType": "square", "extended": 3, "duration": 5400000 }""", 3, BolusType.Square, 90)]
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

    [Fact]
    public async Task SyncDataAsync_ARange_AsksForEveryTypeBetweenItsTwoEnds()
    {
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true);

        await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                From = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                To = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc),
            },
            fixture.Config, CancellationToken.None);

        handler.DataQueries.Should().HaveCount(3).And.OnlyContain(q =>
            q.Contains("startDate=2026-02-01T00:00:00.0000000Z") && q.Contains("endDate=2026-02-03T00:00:00.0000000Z"));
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

    /// <summary>
    /// Tidepool reads every type in one window. A second scheduled run starts it where glucose
    /// resumes after the first, the newest stored reading less the catch-up overlap.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_SecondRunAsksOnlyFromTheFirstRunsNewestReading()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var glucose = new Mock<IGlucosePublisher>();
        glucose.SetupSequence(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null)
            .ReturnsAsync(new DateTime(2026, 3, 1, 11, 50, 0, DateTimeKind.Utc));
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, glucose: glucose.Object);

        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);
        var firstRun = handler.DataQueries.Count;
        await fixture.Service.SyncDataAsync(fixture.Config, CancellationToken.None);

        firstRun.Should().Be(3);
        handler.DataQueries.Take(firstRun).Should().OnlyContain(q => q.Contains("startDate=2025-09-01T12:00:00.0000000Z"));
        handler.DataQueries.Skip(firstRun).Should().HaveCount(3)
            .And.OnlyContain(q => q.Contains("startDate=2026-03-01T11:45:00.0000000Z"));
    }

    /// <summary>
    /// An open request is the scheduled catch-up: every type is read from where glucose resumes, not
    /// from Tidepool's whole history.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_AnOpenRequest_AsksFromTheGlucoseResumePoint()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var glucose = new Mock<IGlucosePublisher>();
        glucose.Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTime(2026, 3, 1, 11, 50, 0, DateTimeKind.Utc));
        var handler = new TidepoolFakeHandler();
        var fixture = new ServiceFixture(handler, withPublisher: true, clock: clock, glucose: glucose.Object);

        await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Config, CancellationToken.None);

        handler.DataQueries.Should().HaveCount(3)
            .And.OnlyContain(q => q.Contains("startDate=2026-03-01T11:45:00.0000000Z"));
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

        internal ServiceFixture(
            TidepoolFakeHandler handler,
            bool withPublisher = false,
            TidepoolConnectorConfiguration? config = null,
            TimeProvider? clock = null,
            IRetryDelayStrategy? retryDelayStrategy = null,
            IGlucosePublisher? glucose = null,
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
                var treatments = new Mock<ITreatmentPublisher>();
                treatments
                    .Setup(p => p.PublishBolusesAsync(
                        It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<Bolus>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedBoluses.AddRange(batch))
                    .ReturnsAsync(true);
                treatments
                    .Setup(p => p.PublishCarbIntakesAsync(
                        It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<string>(),
                        It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                    .Callback<IEnumerable<CarbIntake>, string, WriteOrigin, CancellationToken>(
                        (batch, _, _, _) => PublishedCarbIntakes.AddRange(batch))
                    .ReturnsAsync(true);

                var mock = new Mock<IConnectorPublisher>();
                mock.Setup(p => p.IsAvailable).Returns(true);
                mock.Setup(p => p.Treatments).Returns(treatments.Object);
                mock.Setup(p => p.Glucose).Returns(glucose ?? Mock.Of<IGlucosePublisher>());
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

        internal string BgJson { get; init; } = "[]";
        internal string BolusJson { get; init; } = "[]";
        internal string FoodJson { get; init; } = "[]";

        internal int DataCalls { get; private set; }

        internal List<string> DataQueries { get; } = [];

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
                if (status != HttpStatusCode.OK)
                    return Task.FromResult(new HttpResponseMessage(status));

                if (isBolus)
                    return Task.FromResult(Json(BolusJson));
                if (isFood)
                    return Task.FromResult(Json(FoodJson));

                return Task.FromResult(Json(BgJson));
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
