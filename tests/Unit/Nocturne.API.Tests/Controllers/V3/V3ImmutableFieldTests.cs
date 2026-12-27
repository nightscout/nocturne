using Nocturne.Core.Contracts.V4.Repositories;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Nightscout 15.0.9's v3 PUT and PATCH refuse a change to a field the client may not modify
/// (<c>lib/api3/generic/update/validate.js</c>), accept a value equal to the stored one, and let a record
/// written through v1 take a first <c>app</c> or <c>device</c> and a <c>date</c> equal to its
/// <c>created_at</c>.
/// </summary>
[Trait("Category", "Unit")]
public class V3ImmutableFieldTests
{
    private const string Id = "5f0c00000000000000000001";
    private const long At = 1_765_000_000_000;
    private static readonly string AtInBrisbane =
        DateTimeOffset.FromUnixTimeMilliseconds(At).ToOffset(TimeSpan.FromHours(10)).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");

    private static DefaultHttpContext Request(string? body = null, string contentType = "application/json")
    {
        var context = new DefaultHttpContext();
        if (body is not null)
        {
            context.Request.ContentType = contentType;
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        }

        return context;
    }

    private static T WithRequest<T>(T controller, string? body = null, string contentType = "application/json")
        where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = Request(body, contentType) };
        return controller;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static void ShouldRefuseReadOnly(IActionResult result)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(422);
        JsonSerializer.Serialize(refused.Value)
            .Should().Be("""{"status":422,"message":"Trying to modify read-only document"}""");
    }

    private static void ShouldDeduplicate(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<V3CreateResponse>()
            .Which.IsDeduplication.Should().BeTrue();

    private static void ShouldRefuse(IActionResult result, string field)
    {
        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(400);
        JsonSerializer.Serialize(refused.Value)
            .Should().Be($"{{\"status\":400,\"message\":\"Field {field} cannot be modified by the client\"}}");
    }

    #region Treatments

    private readonly Mock<ITreatmentService> _treatments = new();

    private static Treatment TheStoredTreatment(
        string? app = null, long mills = At, string eventType = "Correction Bolus", bool readOnly = false) => new()
        {
            IsReadOnly = readOnly ? true : null,
            Id = Id,
            EventType = eventType,
            Insulin = 1,
            Mills = mills,
            UtcOffset = 600,
            Created_at = AtInBrisbane,
            AdditionalProperties = app is null ? null : new() { ["app"] = app },
        };

    private TreatmentsController Treatments(Treatment? stored, string? body = null, string contentType = "application/json")
    {
        _treatments.Setup(s => s.GetTreatmentToEditAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _treatments.Setup(s => s.GetUploadedTreatmentAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _treatments.Setup(s => s.GetUploadsAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _treatments.Setup(s => s.GetTreatmentTombstonesAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _treatments.Setup(s => s.PatchTreatmentAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _treatments.Setup(s => s.UpdateTreatmentAsync(Id, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _treatments.Setup(s => s.ReplaceTreatmentAsync(Id, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _treatments.Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> created, WriteOrigin _, CancellationToken _) => new BulkWrite<Treatment>([.. created], 0));
        var documents = new Mock<IDocumentProcessingService>();
        documents.Setup(d => d.ProcessTreatment(It.IsAny<Treatment>())).Returns((Treatment t) => t);
        return WithRequest(
            new TreatmentsController(documents.Object, _treatments.Object, NullLogger<TreatmentsController>.Instance),
            body,
            contentType);
    }

    private void TreatmentPatched(Times times) =>
        _treatments.Verify(s => s.PatchTreatmentAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()), times);

    private void TreatmentReplaced(Times times) =>
        _treatments.Verify(s => s.UpdateTreatmentAsync(Id, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task A_treatment_patch_of_date_to_another_instant_is_refused()
    {
        var result = await Treatments(TheStoredTreatment()).PatchTreatment(Id, Json($$"""{"date":{{At + 60_000}}}"""));

        ShouldRefuse(result, "date");
        TreatmentPatched(Times.Never());
    }

    [Fact]
    public async Task A_treatment_patch_of_the_same_date_is_applied()
    {
        var result = await Treatments(TheStoredTreatment()).PatchTreatment(Id, Json($$"""{"date":{{At}},"notes":"x"}"""));

        result.Should().BeOfType<OkObjectResult>();
        TreatmentPatched(Times.Once());
    }

    [Theory]
    [InlineData("""{"utcOffset":0}""", "utcOffset")]
    [InlineData("""{"eventType":"Meal Bolus"}""", "eventType")]
    [InlineData("""{"isValid":false}""", "isValid")]
    [InlineData("""{"identifier":"5f0c00000000000000000002"}""", "identifier")]
    [InlineData("""{"srvCreated":1}""", "srvCreated")]
    [InlineData("""{"srvModified":1}""", "srvModified")]
    [InlineData("""{"subject":"someone"}""", "subject")]
    [InlineData("""{"modifiedBy":"someone"}""", "modifiedBy")]
    public async Task A_treatment_patch_changing_an_immutable_field_is_refused(string patch, string field)
    {
        var result = await Treatments(TheStoredTreatment()).PatchTreatment(Id, Json(patch));

        ShouldRefuse(result, field);
        TreatmentPatched(Times.Never());
    }

    [Theory]
    [InlineData("""{"utcOffset":600,"eventType":"Correction Bolus"}""")]
    [InlineData("""{"isValid":true}""")]
    [InlineData($$"""{"identifier":"{{Id}}"}""")]
    [InlineData("""{"app":"AAPS","device":"pump"}""")]
    public async Task A_treatment_patch_restating_a_value_or_naming_a_first_app_is_applied(string patch)
    {
        var result = await Treatments(TheStoredTreatment()).PatchTreatment(Id, Json(patch));

        result.Should().BeOfType<OkObjectResult>();
        TreatmentPatched(Times.Once());
    }

    [Fact]
    public async Task A_treatment_patch_changing_the_app_it_holds_is_refused()
    {
        var result = await Treatments(TheStoredTreatment(app: "AAPS")).PatchTreatment(Id, Json("""{"app":"xDrip"}"""));

        ShouldRefuse(result, "app");
    }

    [Fact]
    public async Task A_treatment_patch_of_an_app_stored_empty_is_refused()
    {
        var result = await Treatments(TheStoredTreatment(app: "")).PatchTreatment(Id, Json("""{"app":"AAPS"}"""));

        ShouldRefuse(result, "app");
    }

    [Fact]
    public async Task A_treatment_patch_of_a_device_stored_empty_is_refused()
    {
        var stored = TheStoredTreatment();
        stored.AdditionalProperties = new() { ["device"] = "" };

        var result = await Treatments(stored).PatchTreatment(Id, Json("""{"device":"pump"}"""));

        ShouldRefuse(result, "device");
    }

    [Fact]
    public async Task A_treatment_patch_restating_the_identifier_reads_serve_is_applied_under_another_id_of_the_treatment()
    {
        var row = Guid.CreateVersion7();
        var stored = TheStoredTreatment();
        stored.Id = row.ToString();

        var result = await Treatments(stored)
            .PatchTreatment(Id, Json($$"""{"identifier":"{{MongoObjectId.FromGuid(row)}}","notes":"x"}"""));

        result.Should().BeOfType<OkObjectResult>();
        TreatmentPatched(Times.Once());
    }

    /// <summary>A <c>Last-Modified</c> header has whole seconds, and <c>srvModified</c> has milliseconds.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public async Task A_treatment_patch_conditioned_on_the_second_the_treatment_was_last_written_in_is_applied(
        int secondsAfterTheWrite, bool applied)
    {
        var stored = TheStoredTreatment();
        stored.SrvModified = At + 500;
        var controller = Treatments(stored);
        controller.Request.Headers.IfUnmodifiedSince =
            DateTimeOffset.FromUnixTimeMilliseconds(At).AddSeconds(secondsAfterTheWrite).ToString("R");

        var result = await controller.PatchTreatment(Id, Json("""{"notes":"x"}"""));

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().Be(applied ? 200 : 412);
        TreatmentPatched(applied ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Note")]
    public async Task A_patch_of_the_event_type_of_a_stored_temp_basal_is_answered_and_not_written(string eventType)
    {
        var result = await Treatments(TheStoredTreatment(eventType: "Temp Basal"))
            .PatchTreatment(Id, Json($$"""{"eventType":"{{eventType}}","insulin":0.01,"notes":"x"}"""));

        JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value)
            .Should().Be("""{"status":200}""");
        TreatmentPatched(Times.Never());
    }

    [Theory]
    [InlineData("Temp Basal", """{"eventType":"Temp Basal","duration":5}""")]
    [InlineData("Temp Basal", """{"duration":5}""")]
    [InlineData("Correction Bolus", """{"eventType":"Correction Bolus","insulin":2}""")]
    public async Task A_patch_that_keeps_the_stored_event_type_is_written(string stored, string patch)
    {
        var result = await Treatments(TheStoredTreatment(eventType: stored)).PatchTreatment(Id, Json(patch));

        result.Should().BeOfType<OkObjectResult>();
        TreatmentPatched(Times.Once());
    }

    [Fact]
    public async Task A_patch_of_the_event_type_of_a_stored_temp_basal_that_changes_another_field_is_refused()
    {
        var result = await Treatments(TheStoredTreatment(eventType: "Temp Basal"))
            .PatchTreatment(Id, Json("""{"eventType":"Meal Bolus","utcOffset":0}"""));

        ShouldRefuse(result, "utcOffset");
        TreatmentPatched(Times.Never());
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Note")]
    public async Task A_put_of_the_event_type_of_a_stored_temp_basal_is_answered_and_not_written(string eventType)
    {
        var body = $$"""{"eventType":"{{eventType}}","insulin":0.01,"notes":"x","date":{{At}},"utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(eventType: "Temp Basal"), body)
            .UpdateTreatment(Id, new Treatment { EventType = eventType, Insulin = 0.01, Notes = "x" });

        JsonSerializer.Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value)
            .Should().StartWith("""{"status":200,"lastModified":""");
        TreatmentReplaced(Times.Never());
    }

    [Fact]
    public async Task A_put_that_keeps_the_event_type_of_a_stored_temp_basal_is_written()
    {
        var body = $$"""{"eventType":"Temp Basal","duration":5,"date":{{At}},"utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(eventType: "Temp Basal"), body)
            .UpdateTreatment(Id, new Treatment { EventType = "Temp Basal", Duration = 5 });

        result.Should().BeOfType<OkObjectResult>();
        TreatmentReplaced(Times.Once());
    }

    [Fact]
    public async Task A_treatment_patch_compares_its_event_type_as_purified()
    {
        var processing = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);
        _treatments.Setup(s => s.GetTreatmentToEditAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(TheStoredTreatment());
        _treatments.Setup(s => s.PatchTreatmentAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TheStoredTreatment());
        var controller = WithRequest(new TreatmentsController(processing, _treatments.Object, NullLogger<TreatmentsController>.Instance));

        var result = await controller.PatchTreatment(Id, Json("""{"eventType":"Correction Bolus<script>alert(1)</script>"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_treatment_patch_of_a_missing_treatment_is_not_found()
    {
        var result = await Treatments(null).PatchTreatment(Id, Json("""{"isValid":false}"""));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(404);
        TreatmentPatched(Times.Never());
    }

    [Fact]
    public async Task A_treatment_put_dated_by_the_same_created_at_is_applied()
    {
        var body = $$"""{"eventType":"Correction Bolus","insulin":2,"created_at":"{{AtInBrisbane}}"}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus", Insulin = 2 });

        result.Should().BeOfType<OkObjectResult>();
        TreatmentReplaced(Times.Once());
    }

    [Theory]
    [InlineData("\"1999-12-31T23:59:59Z\"", true)]
    [InlineData("\"2000-01-01T00:00:00Z\"", false)]
    [InlineData("\"1765000060000\"", false)]
    [InlineData("946684800000", false)]
    [InlineData("8640000000000000", false)]
    [InlineData("9000000000000000", true)]
    public async Task A_treatment_put_reads_its_date_as_upstream_does_else_its_created_at(string date, bool applied)
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{date}},"created_at":"{{AtInBrisbane}}","utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        if (applied)
            result.Should().BeOfType<OkObjectResult>();
        else
            ShouldRefuse(result, "date");
    }

    [Fact]
    public async Task A_treatment_stored_at_the_earliest_instant_upstream_reads_in_milliseconds_keeps_that_date()
    {
        var body = """{"eventType":"Correction Bolus","date":"2000-01-01T00:00:00Z","utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(mills: 946_684_800_000), body)
            .UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_treatment_put_reads_a_date_in_seconds_as_upstream_does()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At / 1000}},"utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_treatment_put_of_another_date_is_refused()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At + 1000}},"utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        ShouldRefuse(result, "date");
        TreatmentReplaced(Times.Never());
    }

    [Fact]
    public async Task A_treatment_put_reads_a_missing_utcOffset_from_its_date_as_upstream_does()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At}}}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        ShouldRefuse(result, "utcOffset");
    }

    [Fact]
    public async Task A_treatment_put_setting_isValid_false_is_refused()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At}},"utcOffset":600,"isValid":false}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus", IsValid = false });

        ShouldRefuse(result, "isValid");
        TreatmentReplaced(Times.Never());
    }

    [Theory]
    [InlineData("text/json")]
    [InlineData("application/json; charset=utf-8")]
    public async Task A_treatment_put_is_read_whatever_json_media_type_it_names(string contentType)
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At}},"utcOffset":600}""";

        var result = await Treatments(TheStoredTreatment(), body, contentType)
            .UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_treatment_put_takes_the_identifier_the_route_names()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At}},"utcOffset":600,"identifier":"another"}""";

        var result = await Treatments(TheStoredTreatment(), body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        result.Should().BeOfType<OkObjectResult>();
    }

    #endregion

    #region Entries

    private readonly Mock<IEntryService> _entries = new();

    private EntriesController Entries(
        string? body = null, string device = "G7", IDocumentProcessingService? processing = null, bool readOnly = false)
    {
        var stored = new Entry
        {
            Id = Id,
            Type = "sgv",
            Sgv = 120,
            Mills = At,
            UtcOffset = 0,
            Device = device,
            IsReadOnly = readOnly ? true : null,
        };
        _entries.Setup(s => s.CheckForDuplicateEntryAsync(device, "sgv", At, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(s => s.GetEntryByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(s => s.GetUploadedEntryAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(s => s.PatchEntryAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(s => s.UpdateEntryAsync(Id, It.IsAny<Entry>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(s => s.ReplaceEntryAsync(It.IsAny<string>(), It.IsAny<Entry>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var documents = new Mock<IDocumentProcessingService>();
        documents.Setup(d => d.ProcessEntry(It.IsAny<Entry>())).Returns((Entry e) => e);
        return WithRequest(
            new EntriesController(processing ?? documents.Object, _entries.Object, NullLogger<EntriesController>.Instance), body);
    }

    [Fact]
    public async Task An_entry_patch_of_date_to_another_instant_is_refused()
    {
        var result = await Entries().PatchEntry(Id, Json($$"""{"date":{{At + 300_000}}}"""));

        ShouldRefuse(result, "date");
        _entries.Verify(s => s.PatchEntryAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_entry_patch_of_the_same_date_is_applied()
    {
        var result = await Entries().PatchEntry(Id, Json($$"""{"date":{{At}},"sgv":125}"""));

        result.Should().BeOfType<OkObjectResult>();
        _entries.Verify(s => s.PatchEntryAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_entry_patch_changing_the_device_it_holds_is_refused()
    {
        var result = await Entries().PatchEntry(Id, Json("""{"device":"G6"}"""));

        ShouldRefuse(result, "device");
    }

    [Fact]
    public async Task An_entry_patch_resending_a_device_stored_sanitized_is_applied()
    {
        var processing = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);
        var sent = "<b>G7</b><script>alert(1)</script>";

        var result = await Entries(device: processing.SanitizeHtml(sent), processing: processing)
            .PatchEntry(Id, Json($$"""{"device":"{{sent}}"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task An_entry_patch_of_another_device_holding_markup_is_refused()
    {
        var processing = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

        var result = await Entries(processing: processing).PatchEntry(Id, Json("""{"device":"<b>G6</b>"}"""));

        ShouldRefuse(result, "device");
    }

    [Fact]
    public async Task An_entry_patch_of_another_identifier_is_refused()
    {
        var result = await Entries().PatchEntry(Id, Json("""{"identifier":"another"}"""));

        ShouldRefuse(result, "identifier");
    }

    [Fact]
    public async Task An_entry_put_takes_the_identifier_the_route_names()
    {
        var body = $$"""{"type":"sgv","sgv":125,"date":{{At}},"utcOffset":0,"identifier":"another"}""";

        var result = await Entries(body).UpdateEntry(Id, new Entry { Type = "sgv", Sgv = 125 });

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task An_entry_put_of_another_date_is_refused()
    {
        var body = $$"""{"type":"sgv","sgv":125,"date":{{At + 300_000}},"utcOffset":0}""";

        var result = await Entries(body).UpdateEntry(Id, new Entry { Type = "sgv", Sgv = 125 });

        ShouldRefuse(result, "date");
        _entries.Verify(s => s.UpdateEntryAsync(Id, It.IsAny<Entry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Device status

    private readonly Mock<IDeviceStatusService> _deviceStatuses = new();

    private DeviceStatusController DeviceStatuses(bool readOnly = false, string? body = null, string device = "", IDocumentProcessingService? processing = null)
    {
        var stored = new DeviceStatus
        {
            Id = Id,
            Mills = At,
            CreatedAt = AtInBrisbane,
            UtcOffset = 600,
            Device = device,
            ExtensionData = readOnly ? new() { ["isReadOnly"] = JsonDocument.Parse("true").RootElement.Clone() } : null,
        };
        _deviceStatuses.Setup(s => s.GetDeviceStatusByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _deviceStatuses.Setup(s => s.GetDeviceStatusByUploadedIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _deviceStatuses.Setup(s => s.ReplaceDeviceStatusAsync(Id, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        return WithRequest(new DeviceStatusController(
            _deviceStatuses.Object, processing ?? new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), NullLogger<DeviceStatusController>.Instance), body);
    }

    [Fact]
    public async Task A_device_status_put_is_compared_to_the_stored_device_after_it_is_purified()
    {
        var processing = new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);
        var sent = $$"""{"app":"AAPS","device":"<script>x</script>openaps://phone","date":{{At}},"utcOffset":600}""";

        var result = await DeviceStatuses(body: sent, device: "openaps://phone", processing: processing)
            .UpdateDeviceStatus(Id, Json(sent));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_device_status_put_of_the_same_date_naming_a_first_device_is_applied()
    {
        var result = await DeviceStatuses().UpdateDeviceStatus(
            Id, Json($$"""{"app":"AAPS","device":"openaps://phone","date":{{At}},"utcOffset":600}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_device_status_put_takes_the_identifier_the_route_names()
    {
        var result = await DeviceStatuses().UpdateDeviceStatus(
            Id, Json($$"""{"app":"AAPS","date":{{At}},"utcOffset":600,"identifier":"another"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_device_status_put_of_another_date_is_refused()
    {
        var result = await DeviceStatuses().UpdateDeviceStatus(
            Id, Json($$"""{"app":"AAPS","date":{{At + 1}},"utcOffset":600}"""));

        ShouldRefuse(result, "date");
        _deviceStatuses.Verify(
            s => s.ReplaceDeviceStatusAsync(Id, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Food

    private readonly Mock<IFoodService> _foods = new();

    private FoodController Foods()
    {
        var stored = new Food { Id = Id, Name = "Apple", Type = "food", CreatedAt = "2025-01-01T00:00:00.000Z" };
        var repository = new Mock<IFoodRepository>();
        repository.Setup(r => r.GetFoodByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _foods.Setup(s => s.UpdateFoodAsync(Id, It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        return WithRequest(new FoodController(
            repository.Object, _foods.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<FoodController>.Instance));
    }

    [Fact]
    public async Task A_food_put_is_not_checked_against_a_date_or_utcOffset_food_does_not_keep()
    {
        var result = await Foods().UpdateFood(Id, Json($$"""{"name":"Apple","date":{{At}},"utcOffset":600,"app":"x"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_food_put_takes_the_identifier_the_route_names()
    {
        var result = await Foods().UpdateFood(Id, Json($$"""{"name":"Apple","date":{{At}},"utcOffset":600,"app":"x","identifier":"another"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_food_put_changing_a_field_food_keeps_is_refused()
    {
        var result = await Foods().UpdateFood(Id, Json($$"""{"name":"Apple","date":{{At}},"isValid":false}"""));

        ShouldRefuse(result, "isValid");
        _foods.Verify(
            s => s.UpdateFoodAsync(Id, It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Profiles

    private readonly Mock<IProfileWriteService> _profileWrites = new();

    private ProfileController Profiles(string body, bool dated = true, bool readOnly = false)
    {
        var stored = new Profile
        {
            Id = Id,
            CreatedAt = dated ? AtInBrisbane : null,
            DefaultProfile = "Default",
            ExtensionData = readOnly ? new() { ["isReadOnly"] = JsonDocument.Parse("true").RootElement.Clone() } : null,
        };
        var projection = new Mock<IProfileProjectionService>();
        projection.Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _profileWrites.Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileUpdate(stored, null));
        return WithRequest(new ProfileController(
            projection.Object, _profileWrites.Object, Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>()), body);
    }

    [Fact]
    public async Task A_profile_put_of_the_date_its_created_at_gives_is_applied()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At}},"utcOffset":600}""";

        var result = await Profiles(body).UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        result.Should().BeOfType<OkObjectResult>();
        _profileWrites.Verify(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_profile_put_with_nothing_to_write_answers_400_with_the_message_of_one_with_no_stores()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At}},"utcOffset":600}""";
        var controller = Profiles(body);
        _profileWrites.Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileUpdate(new Profile { Id = Id }, null, NothingToWrite: true));

        var result = await controller.UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        var refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(400);
        JsonSerializer.Serialize(refused.Value).Should()
            .Be($"{{\"status\":400,\"message\":\"Invalid request body\",\"description\":\"{ProfileUpdate.NothingToWriteMessage}\"}}");
    }

    [Fact]
    public async Task A_profile_put_takes_the_identifier_the_route_names()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At}},"utcOffset":600,"identifier":"another"}""";

        var result = await Profiles(body).UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_profile_put_of_a_first_date_for_a_profile_stored_with_no_time_is_refused()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At}},"utcOffset":600}""";

        var result = await Profiles(body, dated: false).UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        ShouldRefuse(result, "date");
    }

    [Fact]
    public async Task A_profile_put_of_another_date_is_refused()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At + 60_000}},"utcOffset":600}""";

        var result = await Profiles(body).UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        ShouldRefuse(result, "date");
        _profileWrites.Verify(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Settings

    private readonly Mock<ISettingsRepository> _settings = new();

    private SettingsController Settings(bool dated = true, bool? isValid = null)
    {
        var stored = dated
            ? new Settings
            {
                Id = Id,
                Key = "aaps",
                UtcOffset = 0,
                IsValid = isValid,
                AdditionalProperties = new() { ["date"] = JsonSerializer.SerializeToElement(At) },
            }
            : new Settings { Id = Id, Key = "aaps" };
        _settings.Setup(s => s.PutSettingsAsync("aaps", It.IsAny<Settings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SettingsPutOutcome.Replaced);
        _settings.Setup(s => s.GetSettingsByIdAsync("aaps", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _settings.Setup(s => s.UpdateSettingsAsync("aaps", It.IsAny<Settings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        return WithRequest(new SettingsController(
            _settings.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<SettingsController>.Instance));
    }

    [Fact]
    public async Task A_settings_patch_of_date_to_another_instant_is_refused()
    {
        var result = await Settings().PatchSettings("aaps", Json($$"""{"date":{{At + 1}}}"""));

        ShouldRefuse(result, "date");
        _settings.Verify(s => s.UpdateSettingsAsync("aaps", It.IsAny<Settings>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_settings_patch_of_the_same_date_is_applied()
    {
        var result = await Settings().PatchSettings("aaps", Json($$$"""{"date":{{{At}}},"value":{"a":1}}"""));

        result.Should().BeOfType<OkObjectResult>();
        _settings.Verify(s => s.UpdateSettingsAsync("aaps", It.IsAny<Settings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_settings_patch_compares_isValid_with_the_one_stored(bool sent, bool applied)
    {
        var result = await Settings(isValid: true).PatchSettings("aaps", Json($$"""{"isValid":{{(sent ? "true" : "false")}}}"""));

        if (applied)
            result.Should().BeOfType<OkObjectResult>();
        else
            ShouldRefuse(result, "isValid");
    }

    [Fact]
    public async Task A_settings_patch_of_another_identifier_is_refused()
    {
        var result = await Settings().PatchSettings("aaps", Json("""{"identifier":"another"}"""));

        ShouldRefuse(result, "identifier");
    }

    [Fact]
    public async Task A_settings_put_takes_the_identifier_the_route_names()
    {
        var result = await Settings().UpdateSettings(
            "aaps", Json($$"""{"key":"aaps","value":1,"date":{{At}},"utcOffset":0,"identifier":"another"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_settings_put_inserting_a_document_cannot_set_isValid_false()
    {
        var result = await Settings().UpdateSettings("units", Json($$"""{"key":"units","value":"mmol","date":{{At}},"utcOffset":0,"app":"AAPS","isValid":false}"""));

        ShouldRefuse(result, "isValid");
    }

    [Fact]
    public async Task A_settings_create_cannot_set_isValid_false()
    {
        var result = await Settings().CreateSettings(Json("""{"key":"units","value":"mmol","isValid":false,"app":"it","date":1792481008798}"""));

        ShouldRefuse(result, "isValid");
    }

    [Fact]
    public async Task A_settings_patch_gives_a_document_stored_without_a_date_its_first_one()
    {
        var result = await Settings(dated: false).PatchSettings("aaps", Json($$"""{"date":{{At}},"utcOffset":600}"""));

        result.Should().BeOfType<OkObjectResult>();
        _settings.Verify(s => s.UpdateSettingsAsync("aaps", It.IsAny<Settings>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Read-only documents and a create that matches a stored document

    [Theory]
    [InlineData("isReadOnly")]
    [InlineData("readOnly")]
    [InlineData("readonly")]
    public async Task A_patch_of_a_document_flagged_read_only_by_any_spelling_is_refused_with_422(string flag)
    {
        var stored = TheStoredTreatment();
        stored.AdditionalProperties = new() { [flag] = true };

        var result = await Treatments(stored).PatchTreatment(Id, Json("""{"notes":"x"}"""));

        ShouldRefuseReadOnly(result);
        TreatmentPatched(Times.Never());
    }

    [Fact]
    public async Task A_patch_of_a_document_flagged_readOnly_false_is_applied()
    {
        var stored = TheStoredTreatment();
        stored.AdditionalProperties = new() { ["readOnly"] = false };

        var result = await Treatments(stored).PatchTreatment(Id, Json("""{"notes":"x"}"""));

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_read_only_treatment_is_refused_a_put_and_a_patch_whatever_they_change()
    {
        var put = await Treatments(TheStoredTreatment(readOnly: true), $$"""{"eventType":"Correction Bolus","date":{{At}},"utcOffset":600}""")
            .UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });
        var patch = await Treatments(TheStoredTreatment(readOnly: true)).PatchTreatment(Id, Json("""{"utcOffset":0}"""));

        ShouldRefuseReadOnly(put);
        ShouldRefuseReadOnly(patch);
        TreatmentReplaced(Times.Never());
        TreatmentPatched(Times.Never());
    }

    [Fact]
    public async Task A_read_only_entry_is_refused_a_put_and_a_patch()
    {
        var put = await Entries($$"""{"type":"sgv","sgv":125,"date":{{At}},"utcOffset":0}""", readOnly: true)
            .UpdateEntry(Id, new Entry { Type = "sgv", Sgv = 125 });
        var patch = await Entries(readOnly: true).PatchEntry(Id, Json("""{"sgv":125}"""));

        ShouldRefuseReadOnly(put);
        ShouldRefuseReadOnly(patch);
        _entries.Verify(s => s.UpdateEntryAsync(Id, It.IsAny<Entry>(), It.IsAny<CancellationToken>()), Times.Never);
        _entries.Verify(s => s.PatchEntryAsync(Id, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_read_only_device_status_is_refused_a_put()
    {
        var result = await DeviceStatuses(readOnly: true).UpdateDeviceStatus(
            Id, Json($$"""{"app":"AAPS","date":{{At}},"utcOffset":600}"""));

        ShouldRefuseReadOnly(result);
        _deviceStatuses.Verify(
            s => s.ReplaceDeviceStatusAsync(Id, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_read_only_profile_is_refused_a_put()
    {
        var body = $$"""{"defaultProfile":"Default","date":{{At}},"utcOffset":600}""";

        var result = await Profiles(body, readOnly: true).UpdateProfile(Id, new Profile { DefaultProfile = "Default" });

        ShouldRefuseReadOnly(result);
        _profileWrites.Verify(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_read_only_document_is_refused_before_a_changed_immutable_field_is()
    {
        var result = await Treatments(TheStoredTreatment(readOnly: true)).PatchTreatment(Id, Json("""{"utcOffset":0}"""));

        ShouldRefuseReadOnly(result);
    }

    private void TreatmentRewritten(Times times) =>
        _treatments.Verify(s => s.ReplaceTreatmentAsync(Id, It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), times);

    private void TreatmentCreated(Times times) =>
        _treatments.Verify(
            s => s.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), times);

    private static string TreatmentPost(string? field = null, object? value = null)
    {
        var body = new JsonObject
        {
            ["identifier"] = Id,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 1,
            ["date"] = At,
            ["utcOffset"] = 600,
            ["app"] = "AAPS",
        };
        if (field is not null)
            body[field] = JsonSerializer.SerializeToNode(value);
        return body.ToJsonString();
    }

    private Task<ActionResult> PostTreatment(Treatment? stored, string body, string eventType = "Correction Bolus") =>
        Treatments(stored, body).CreateTreatment(new Treatment { Id = Id, EventType = eventType, Insulin = 1 });

    [Fact]
    public async Task A_treatment_post_resending_the_stored_document_replaces_it()
    {
        var result = await PostTreatment(TheStoredTreatment(app: "AAPS"), TreatmentPost());

        ShouldDeduplicate(result);
        TreatmentRewritten(Times.Once());
        TreatmentCreated(Times.Never());
    }

    [Fact]
    public async Task A_treatment_post_resending_the_stored_document_is_a_deduplication_whatever_time_it_is_conditioned_on()
    {
        var stored = TheStoredTreatment(app: "AAPS");
        stored.SrvModified = At;
        var controller = Treatments(stored, TreatmentPost());
        controller.Request.Headers.IfUnmodifiedSince = DateTimeOffset.UnixEpoch.ToString("R");

        var result = await controller.CreateTreatment(new Treatment { Id = Id, EventType = "Correction Bolus", Insulin = 1 });

        ShouldDeduplicate(result);
        TreatmentRewritten(Times.Once());
    }

    [Theory]
    [InlineData("utcOffset", 0)]
    [InlineData("app", "xDrip")]
    [InlineData("srvCreated", 1)]
    [InlineData("subject", "someone")]
    [InlineData("date", At + 60_000)]
    public async Task A_treatment_post_that_matches_a_stored_document_and_changes_an_immutable_field_is_refused(
        string field, object value)
    {
        var result = await PostTreatment(TheStoredTreatment(app: "AAPS"), TreatmentPost(field, value));

        ShouldRefuse(result, field);
        TreatmentRewritten(Times.Never());
        TreatmentCreated(Times.Never());
    }

    [Fact]
    public async Task A_treatment_post_to_a_read_only_stored_document_is_refused_with_422()
    {
        var result = await PostTreatment(TheStoredTreatment(app: "AAPS", readOnly: true), TreatmentPost());

        ShouldRefuseReadOnly(result);
        TreatmentCreated(Times.Never());
    }

    [Fact]
    public async Task A_treatment_post_is_of_the_document_its_identifier_names_before_its_id()
    {
        var result = await PostTreatment(TheStoredTreatment(app: "AAPS"), TreatmentPost("identifier", "5f0c00000000000000000002"));

        result.Should().BeOfType<CreatedAtActionResult>().Which.RouteValues!["id"].Should().Be("5f0c00000000000000000002");
        TreatmentRewritten(Times.Never());
    }

    [Fact]
    public async Task A_treatment_post_of_another_event_type_for_a_stored_temp_basal_is_a_deduplication_not_a_refusal()
    {
        var result = await PostTreatment(
            TheStoredTreatment(app: "AAPS", eventType: "Temp Basal"), TreatmentPost("eventType", "Meal Bolus"), "Meal Bolus");

        ShouldDeduplicate(result);
        TreatmentRewritten(Times.Never());
        TreatmentCreated(Times.Never());
    }

    [Fact]
    public async Task A_treatment_post_of_another_event_type_for_another_stored_treatment_is_refused()
    {
        var result = await PostTreatment(TheStoredTreatment(app: "AAPS"), TreatmentPost("eventType", "Meal Bolus"), "Meal Bolus");

        ShouldRefuse(result, "eventType");
    }

    private static string EntryPost(int utcOffset = 0) =>
        $$"""{"type":"sgv","sgv":120,"date":{{At}},"utcOffset":{{utcOffset}},"device":"G7"}""";

    [Fact]
    public async Task An_entry_post_resending_the_stored_document_is_a_deduplication()
    {
        var result = await Entries(EntryPost()).CreateEntry(new Entry { Type = "sgv", Sgv = 120, Mills = At, Device = "G7" });

        ShouldDeduplicate(result);
        _entries.Verify(s => s.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_entry_post_matching_a_stored_entry_and_changing_its_utc_offset_is_refused()
    {
        var result = await Entries(EntryPost(utcOffset: 600)).CreateEntry(new Entry { Type = "sgv", Sgv = 120, Mills = At, Device = "G7" });

        ShouldRefuse(result, "utcOffset");
    }

    [Fact]
    public async Task An_entry_post_to_a_read_only_stored_entry_is_refused_with_422()
    {
        var result = await Entries(EntryPost(), readOnly: true)
            .CreateEntry(new Entry { Type = "sgv", Sgv = 120, Mills = At, Device = "G7" });

        ShouldRefuseReadOnly(result);
    }

    private static string DeviceStatusPost(long date = At) =>
        $$"""{"_id":"{{Id}}","app":"AAPS","device":"openaps://phone","date":{{date}},"utcOffset":600}""";

    [Fact]
    public async Task A_device_status_post_resending_the_stored_document_is_a_deduplication()
    {
        var json = Json(DeviceStatusPost());

        var result = await DeviceStatuses().CreateDeviceStatus(json);

        ShouldDeduplicate(result);
    }

    [Fact]
    public async Task A_device_status_post_matching_a_stored_document_and_changing_its_date_is_refused()
    {
        var result = await DeviceStatuses().CreateDeviceStatus(Json(DeviceStatusPost(At + 1)));

        ShouldRefuse(result, "date");
    }

    [Fact]
    public async Task A_device_status_post_of_a_one_element_array_matching_a_stored_document_and_changing_its_date_is_refused()
    {
        var result = await DeviceStatuses().CreateDeviceStatus(Json($"[{DeviceStatusPost(At + 1)}]"));

        ShouldRefuse(result, "date");
    }

    [Fact]
    public async Task A_device_status_post_to_a_read_only_stored_document_is_refused_with_422()
    {
        var result = await DeviceStatuses(readOnly: true).CreateDeviceStatus(Json(DeviceStatusPost()));

        ShouldRefuseReadOnly(result);
    }

    #endregion

    #region A PUT of an id nothing is stored under

    [Fact]
    public async Task A_treatment_put_of_a_missing_id_stores_it_under_that_id()
    {
        var body = $$"""{"eventType":"Correction Bolus","date":{{At}}}""";

        var result = await Treatments(null, body).UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus" });

        result.Should().BeOfType<CreatedAtActionResult>().Which.RouteValues!["id"].Should().Be(Id);
        TreatmentReplaced(Times.Once());
        TreatmentCreated(Times.Once());
    }

    [Fact]
    public async Task A_treatment_put_of_a_missing_id_setting_isValid_false_is_refused()
    {
        var result = await Treatments(null, """{"eventType":"Correction Bolus","isValid":false}""")
            .UpdateTreatment(Id, new Treatment { EventType = "Correction Bolus", IsValid = false });

        ShouldRefuse(result, "isValid");
        TreatmentReplaced(Times.Never());
    }

    [Fact]
    public async Task An_entry_put_of_a_missing_id_is_written_as_before()
    {
        var controller = Entries($$"""{"type":"sgv","sgv":125,"date":{{At}}}""");
        _entries.Setup(s => s.GetEntryByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync((Entry?)null);

        var result = await controller.UpdateEntry(Id, new Entry { Type = "sgv", Sgv = 125 });

        result.Should().BeOfType<OkObjectResult>();
        _entries.Verify(s => s.UpdateEntryAsync(Id, It.IsAny<Entry>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_entry_put_of_a_missing_id_setting_isValid_false_is_refused()
    {
        var controller = Entries("""{"type":"sgv","sgv":125,"isValid":false}""");
        _entries.Setup(s => s.GetEntryByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync((Entry?)null);

        var result = await controller.UpdateEntry(Id, new Entry { Type = "sgv", Sgv = 125, IsValid = false });

        ShouldRefuse(result, "isValid");
        _entries.Verify(s => s.UpdateEntryAsync(Id, It.IsAny<Entry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_device_status_put_of_a_missing_id_is_written_as_before_unless_it_sets_isValid_false(bool invalid)
    {
        _deviceStatuses.Setup(s => s.GetDeviceStatusByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync((DeviceStatus?)null);
        _deviceStatuses.Setup(s => s.ReplaceDeviceStatusAsync(Id, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceStatus { Id = Id });
        var controller = WithRequest(new DeviceStatusController(
            _deviceStatuses.Object, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), NullLogger<DeviceStatusController>.Instance));

        var result = await controller.UpdateDeviceStatus(
            Id, Json($$"""{"app":"AAPS","date":{{At}}{{(invalid ? ",\"isValid\":false" : "")}}}"""));

        if (invalid)
            ShouldRefuse(result, "isValid");
        else
            result.Should().BeOfType<OkObjectResult>();
        _deviceStatuses.Verify(
            s => s.ReplaceDeviceStatusAsync(Id, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()),
            invalid ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_food_put_of_a_missing_id_is_written_as_before_unless_it_sets_isValid_false(bool invalid)
    {
        var repository = new Mock<IFoodRepository>();
        repository.Setup(r => r.GetFoodByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync((Food?)null);
        _foods.Setup(s => s.UpdateFoodAsync(Id, It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Food { Id = Id });
        var controller = WithRequest(new FoodController(
            repository.Object, _foods.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<FoodController>.Instance));

        var result = await controller.UpdateFood(
            Id, Json($$"""{"name":"Apple","date":{{At}}{{(invalid ? ",\"isValid\":false" : "")}}}"""));

        if (invalid)
            ShouldRefuse(result, "isValid");
        else
            result.Should().BeOfType<OkObjectResult>();
        _foods.Verify(
            s => s.UpdateFoodAsync(Id, It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()),
            invalid ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_profile_put_of_a_missing_id_is_written_as_before_unless_it_sets_isValid_false(bool invalid)
    {
        var projection = new Mock<IProfileProjectionService>();
        projection.Setup(p => p.GetProfileByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync((Profile?)null);
        _profileWrites.Setup(w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileUpdate(new Profile { Id = Id }, null));
        var controller = WithRequest(
            new ProfileController(
                projection.Object, _profileWrites.Object, Mock.Of<IDocumentProcessingService>(),
                NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>()),
            $$"""{"defaultProfile":"Default","date":{{At}}}""");

        var result = await controller.UpdateProfile(Id, new Profile { DefaultProfile = "Default", IsValid = invalid ? false : null });

        if (invalid)
            ShouldRefuse(result, "isValid");
        else
            result.Should().BeOfType<CreatedAtActionResult>();
        _profileWrites.Verify(
            w => w.UpdateProfileAsync(Id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()),
            invalid ? Times.Never() : Times.Once());
    }

    #endregion
}
