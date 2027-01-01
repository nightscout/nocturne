using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Uploads;

[Trait("Category", "Unit")]
public class RejectedUploadRecorderTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private readonly Mock<IRejectedUploadStore> _store = new();
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<ITenantOwnerResolver> _owners = new();
    private readonly List<RejectedUpload> _kept = [];
    private readonly RejectedUploadRecorder _recorder;

    public RejectedUploadRecorderTests()
    {
        var tenant = SettableTenantAccessor.Resolved(Tenant);
        _owners.Setup(o => o.GetOwnerSubjectIdAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        _store.Setup(s => s.UpsertAsync(It.IsAny<RejectedUpload>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RejectedUpload upload, CancellationToken _) =>
            {
                var isNew = _kept.All(k => k.Identity != upload.Identity);
                _kept.Add(upload);
                return isNew;
            });
        _recorder = new RejectedUploadRecorder(
            _store.Object, _notifications.Object, _owners.Object, tenant,
            TimeProvider.System, NullLogger<RejectedUploadRecorder>.Instance);
    }

    [Fact]
    public async Task Keeps_a_refused_treatment_as_received_and_tells_the_owner()
    {
        var treatment = new Treatment { Id = "t-1", EventType = "Note", Notes = "hi", EnteredBy = "xDrip", DataSource = "nightscout" };

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var upload = _kept.Should().ContainSingle().Subject;
        upload.RecordType.Should().Be("treatment");
        upload.Reason.Should().Be("too long");
        upload.App.Should().Be("xDrip");
        upload.Origin.Should().Be("nightscout");
        JsonDocument.Parse(upload.Payload).RootElement.GetProperty("notes").GetString().Should().Be("hi");
        VerifyNotified(Times.Once());
    }

    [Fact]
    public async Task Keeps_no_credential_of_a_body_refused_before_it_was_read()
    {
        var treatment = NightscoutUploadBody.ReadObject<Treatment>(JsonDocument.Parse(
            """{"eventType":"Correction Bolus","insulin":"2,5U","secret":"s","token":{"a":1},"pump":{"token":"nested"}}""").RootElement)!;

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var payload = JsonDocument.Parse(_kept.Single().Payload).RootElement;
        payload.TryGetProperty("secret", out _).Should().BeFalse();
        payload.TryGetProperty("token", out _).Should().BeFalse();
        payload.GetProperty("insulin").GetString().Should().Be("2,5U");
        payload.GetProperty("pump").GetProperty("token").GetString().Should().Be("nested");
    }

    [Theory]
    [InlineData("""{"eventType":"Correction Bolus","insulin":"2,5U"}""", "insulin", "\"2,5U\"")]
    [InlineData("""{"eventType":"Correction Bolus","Insulin":"2,5U"}""", "Insulin", "\"2,5U\"")]
    [InlineData("""{"eventType":"Correction Bolus","amount":{"units":2.5}}""", "amount", """{"units":2.5}""")]
    [InlineData("""{"eventType":"Meal Bolus","insulin":2,"carbs":[20]}""", "carbs", "[20]")]
    [InlineData("""{"eventType":"Temp Basal","rate":"0,8","duration":30}""", "rate", "\"0,8\"")]
    [InlineData("""{"eventType":"Temp Basal","absolute":"0,8","duration":30}""", "absolute", "\"0,8\"")]
    [InlineData("""{"eventType":"Temp Basal","percent":"-50 %","duration":30}""", "percent", "\"-50 %\"")]
    [InlineData("""{"eventType":"Temp Basal","absolute":0.8,"duration":"30 min"}""", "duration", "\"30 min\"")]
    [InlineData("""{"eventType":"Temp Basal","absolute":0.8,"durationInMilliseconds":"30 min"}""", "durationInMilliseconds", "\"30 min\"")]
    public async Task Shows_a_dose_that_is_no_number_as_it_was_sent_and_nowhere_else(string sent, string field, string value)
    {
        var treatment = NightscoutUploadBody.ReadObject<Treatment>(JsonDocument.Parse(sent).RootElement)!;

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var payload = JsonDocument.Parse(_kept.Single().Payload).RootElement;
        payload.EnumerateObject().Where(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle().Which.Should().Match<JsonProperty>(p => p.Name == field && p.Value.GetRawText() == value);
        payload.GetProperty("eventType").GetString().Should().Be(treatment.EventType);
        NightscoutJsonBody.ToServed(treatment).ToJsonString().Should().NotContain(value);
        NightscoutJsonBody.ToBody(treatment).ToJsonString().Should().NotContain(value);
        JsonSerializer.Serialize(treatment).Should().NotContain(value);
    }

    [Fact]
    public async Task A_dose_as_sent_is_bounded_and_made_storable_as_any_text()
    {
        var treatment = new Treatment { Id = "t-1", EventType = "Correction Bolus" };
        UnreadDoseFields.KeepSent(treatment, JsonDocument.Parse(
            $$"""{"insulin":"2\u0000{{new string('5', 5000)}}"}""").RootElement);

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("insulin").GetString()
            .Should().StartWith("2\uFFFD5").And.HaveLength(RejectedUploadRecorder.MaxStringLength + 1);
    }

    [Fact]
    public async Task Half_a_surrogate_pair_in_a_name_or_a_dose_does_not_refuse_the_document()
    {
        var treatment = new Treatment { Id = "t-1", EventType = "Temp Basal" };
        UnreadDoseFields.KeepSent(treatment, JsonDocument.Parse("""{"x\ud800":1,"rate":"0,8\ud800"}""").RootElement);

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("rate").GetString().Should().Be("0,8\uFFFD");
    }

    [Fact]
    public async Task An_excerpt_shows_the_dose_as_sent()
    {
        var treatment = new Treatment
        {
            Id = "t-1",
            EventType = "Correction Bolus",
            AdditionalProperties = Enumerable.Range(0, 4000).ToDictionary(i => $"key{i}", i => (object)"value"),
        };
        UnreadDoseFields.KeepSent(treatment, JsonDocument.Parse("""{"insulin":"2,5U"}""").RootElement);

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("excerpt").GetString().Should().Contain("2,5U");
    }

    [Theory]
    [InlineData("""{"insulin":{"a":1,"a":2}}""", "insulin", """{"a":2}""")]
    [InlineData("""{"insulin":{"a\u0000":1,"a\ufffd":2}}""", "insulin", """{"a\uFFFD":2}""")]
    [InlineData("""{"other":{"a":1,"a":2}}""", "other", """{"a":2}""")]
    [InlineData("""{"insulin":1e200000}""", "insulin", "\"1e200000\"")]
    [InlineData("""{"insulin":[1e131000,1e-200000,2.5]}""", "insulin", """["1e131000","1e-200000",2.5]""")]
    [InlineData("""{"other":[1e131000]}""", "other", """["1e131000"]""")]
    [InlineData("""{"insuli\u006e":"2,5U"}""", "insulin", "\"2,5U\"")]
    [InlineData("""{"insulin":"2,5U","insulin":3}""", "insulin", "3")]
    public async Task Odd_json_is_kept_in_a_form_the_store_takes(string sent, string field, string kept)
    {
        var treatment = NightscoutUploadBody.ReadObject<Treatment>(JsonDocument.Parse(sent).RootElement)!;

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty(field).GetRawText().Should().Be(kept);
    }

    [Fact]
    public async Task A_resend_of_a_kept_upload_does_not_tell_the_owner_again()
    {
        var treatment = new Treatment { Id = "t-1", EventType = "Note", Notes = "hi" };

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);
        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        _kept.Select(k => k.Identity).Distinct().Should().ContainSingle();
        VerifyNotified(Times.Once());
    }

    [Fact]
    public async Task Without_a_client_id_the_payload_is_the_identity()
    {
        await _recorder.RecordTreatmentsAsync([Refused(new Treatment { EventType = "Note", Notes = "a" })]);
        await _recorder.RecordTreatmentsAsync([Refused(new Treatment { EventType = "Note", Notes = "a" })]);
        await _recorder.RecordTreatmentsAsync([Refused(new Treatment { EventType = "Note", Notes = "b" })]);

        _kept.Select(k => k.Identity).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Text_jsonb_cannot_hold_is_replaced_so_the_refusal_can_be_kept()
    {
        var escaped = JsonDocument.Parse("{\"x\":\"\\ud800\"}").RootElement.GetProperty("x");
        var treatment = new Treatment
        {
            Id = "t-1",
            EventType = "Note",
            Notes = "a\uD800b\0c\U0001F600",
            AdditionalProperties = new() { ["raw"] = escaped },
        };

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var payload = JsonDocument.Parse(_kept.Single().Payload).RootElement;
        payload.GetProperty("notes").GetString().Should().Be("a\uFFFDb\uFFFDc\U0001F600");
        payload.GetProperty("raw").GetString().Should().Be("\uFFFD");
    }

    [Theory]
    [InlineData("pair", "\\ud83d\\ude00", "\\ud83d\\ude00")]
    [InlineData("lone high", "x\\ud800y", "x\\ufffdy")]
    [InlineData("lone low", "x\\ude00y", "x\\ufffdy")]
    [InlineData("nul", "x\\u0000y", "x\\ufffdy")]
    [InlineData("escaped backslash", "x\\\\ud800y", "x\\\\ud800y")]
    public void Escapes_jsonb_refuses_are_replaced_and_no_others(string escape, string value, string expected)
    {
        Nocturne.Infrastructure.Data.StorableText.RepairJsonEscapes("{\"a\":\"" + value + "\"}")
            .Should().Be("{\"a\":\"" + expected + "\"}", escape);
    }

    [Fact]
    public async Task A_large_record_is_kept_bounded_with_its_original_size()
    {
        var treatment = new Treatment { Id = "t-1", EventType = "Note", Notes = new string('n', 100_000) };

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var upload = _kept.Single();
        upload.PayloadBytes.Should().BeGreaterThan(100_000);
        upload.Payload.Length.Should().BeLessThan(RejectedUploadRecorder.MaxPayloadLength);
        JsonDocument.Parse(upload.Payload).RootElement.GetProperty("notes").GetString()
            .Should().HaveLength(RejectedUploadRecorder.MaxStringLength + 1).And.EndWith("…");
    }

    [Fact]
    public async Task A_string_is_cut_before_the_first_half_of_a_surrogate_pair_rather_than_through_it()
    {
        var notes = new string('n', RejectedUploadRecorder.MaxStringLength - 1) + "\U0001F600tail";

        await _recorder.RecordTreatmentsAsync([Refused(new Treatment { Id = "t-1", EventType = "Note", Notes = notes })]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("notes").GetString()
            .Should().Be(new string('n', RejectedUploadRecorder.MaxStringLength - 1) + "…");
    }

    [Fact]
    public async Task A_string_of_exactly_the_length_is_kept_as_it_came()
    {
        var notes = new string('n', RejectedUploadRecorder.MaxStringLength - 2) + "\U0001F600";

        await _recorder.RecordTreatmentsAsync([Refused(new Treatment { Id = "t-1", EventType = "Note", Notes = notes })]);

        JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("notes").GetString().Should().Be(notes);
    }

    [Fact]
    public async Task A_record_still_too_long_after_its_strings_are_cut_is_kept_as_an_excerpt()
    {
        var treatment = new Treatment
        {
            Id = "t-1",
            EventType = "Note",
            AdditionalProperties = Enumerable.Range(0, 4000).ToDictionary(i => $"key{i}", i => (object)"value"),
        };

        await _recorder.RecordTreatmentsAsync([Refused(treatment)]);

        var excerpt = JsonDocument.Parse(_kept.Single().Payload).RootElement.GetProperty("excerpt").GetString();
        excerpt.Should().HaveLength(RejectedUploadRecorder.MaxPayloadLength);
    }

    public static TheoryData<Exception> StoreFailures => new()
    {
        new DbUpdateException("store refused"),
        new RetryLimitExceededException("retries exhausted", new TimeoutException()),
    };

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task One_refusal_that_cannot_be_kept_does_not_lose_the_others(Exception failure)
    {
        _store.Setup(s => s.UpsertAsync(It.Is<RejectedUpload>(u => u.Payload.Contains("bad")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        await _recorder.RecordTreatmentsAsync(
        [
            Refused(new Treatment { Id = "t-1", Notes = "bad" }),
            Refused(new Treatment { Id = "t-2", Notes = "good" }),
        ]);

        _kept.Should().ContainSingle().Which.Payload.Should().Contain("good");
        VerifyNotified(Times.Once());
    }

    [Fact]
    public async Task A_defect_keeping_a_refusal_is_not_swallowed()
    {
        var defect = new InvalidOperationException("a second operation was started on this context");
        _store.Setup(s => s.UpsertAsync(It.IsAny<RejectedUpload>(), It.IsAny<CancellationToken>())).ThrowsAsync(defect);

        var record = () => _recorder.RecordTreatmentsAsync([Refused(new Treatment { Id = "t-1", Notes = "hi" })]);

        (await record.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task A_defect_telling_the_owner_is_not_swallowed()
    {
        var defect = new InvalidOperationException("a second operation was started on this context");
        _notifications.Setup(n => n.ArchiveBySourceAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationArchiveReason>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var record = () => _recorder.RecordTreatmentsAsync([Refused(new Treatment { Id = "t-1", Notes = "hi" })]);

        (await record.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task A_notification_that_cannot_be_written_does_not_fail_the_record(Exception failure)
    {
        _notifications.Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var record = () => _recorder.RecordTreatmentsAsync([Refused(new Treatment { Id = "t-1", Notes = "hi" })]);

        await record.Should().NotThrowAsync();
        _kept.Should().ContainSingle();
    }

    [Fact]
    public async Task Clearing_the_last_ones_resolves_the_notification()
    {
        var ids = new[] { Guid.NewGuid() };
        _store.Setup(s => s.DeleteAsync(ids, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        _store.Setup(s => s.GetAsync(1, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedResponse<RejectedUpload> { Pagination = new PaginationInfo(1, 0, 0) });

        (await _recorder.ClearAsync(ids)).Should().Be(1);

        _notifications.Verify(n => n.ArchiveBySourceAsync(
            "owner", InAppNotificationType.DataRejectedUploads, It.IsAny<string>(), NotificationArchiveReason.Completed, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static BulkWriteRejection<Treatment> Refused(Treatment treatment) => new(0, treatment, "too long");

    private void VerifyNotified(Times times) =>
        _notifications.Verify(n => n.CreateNotificationAsync(
            "owner", InAppNotificationType.DataRejectedUploads, "rejected_uploads", It.IsAny<NotificationCategory?>(),
            It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(),
            It.IsAny<CancellationToken>()),
            times);
}
