using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.AidConfigurations;

[Trait("Category", "Unit")]
public class AidConfigurationRecorderTests
{
    private readonly Mock<IAidConfigurationRepository> _history = new();
    private readonly List<AidConfigurationObservation> _recorded = [];

    public AidConfigurationRecorderTests() =>
        _history.Setup(h => h.RecordAsync(It.IsAny<IReadOnlyCollection<AidConfigurationObservation>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<AidConfigurationObservation> reports, CancellationToken _) => _recorded.AddRange(reports))
            .Returns(Task.CompletedTask);

    private AidConfigurationRecorder Recorder =>
        new(_history.Object, TimeProvider.System, NullLogger<AidConfigurationRecorder>.Instance);

    [Fact]
    public async Task A_created_or_replaced_document_is_recorded_and_a_deleted_one_or_another_record_is_not()
    {
        await Recorder.OnChangedAsync(
            RecordsChanged.Of(WriteOrigin.Live, created: [Document("1")], updated: [Document("2")], deleted: [Document("3")]), default);
        await Recorder.OnChangedAsync(RecordsChanged.Of(WriteOrigin.Live, created: [new Food()]), default);

        _recorded.Select(r => r.Configuration.Version).Should().Equal("1", "2");
    }

    [Fact]
    public async Task A_document_a_connector_read_is_recorded_and_another_one_is_not()
    {
        (await Recorder.RecordAsync(Document("1"), default)).Should().BeTrue();
        var other = Document("2");
        other.Key = "aaps_clientcontrol_key_phone";
        await Recorder.RecordAsync(other, default);

        _recorded.Select(r => (r.Configuration.Version, r.Source)).Should().Equal(("1", AidConfigurationSource.SettingsDocument));
    }

    [Fact]
    public async Task An_upload_with_no_configuration_asks_the_store_nothing()
    {
        await Recorder.RecordAsync([new DeviceStatusExtras { Extras = new() { ["app"] = "AAPS" } }], default);

        _history.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_history_the_store_refuses_does_not_fail_the_upload()
    {
        _history.Setup(h => h.RecordAsync(It.IsAny<IReadOnlyCollection<AidConfigurationObservation>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException());

        (await Recorder.RecordAsync(Document("1"), default)).Should().BeFalse();
        await Recorder.Invoking(r => r.OnChangedAsync(RecordsChanged.Of(WriteOrigin.Live, created: [Document("1")]), default))
            .Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_batch_of_statuses_records_each_configuration_at_the_time_of_its_status()
    {
        var decomposer = DeviceStatusDecomposerDoubles.Stored(
            TestDbContextFactory.ForInMemoryDatabase($"aid_configurations_{Guid.NewGuid()}", Guid.NewGuid()), new AuditContext(), configurations: _history.Object);
        DeviceStatus Status(long mills, string? version) => new()
        {
            Mills = mills,
            Device = "openaps://phone",
            ExtensionData = version is null
                ? null
                : new() { ["configuration"] = JsonSerializer.SerializeToElement(new { version }), ["app"] = JsonSerializer.SerializeToElement("AAPS") },
        };

        await decomposer.DecomposeBatchAsync(
            [Status(1_796_112_000_000, "3.4.0"), Status(1_796_112_300_000, null), Status(1_796_115_600_000, "3.4.1")], null, WriteOrigin.Live);

        _recorded.Select(r => (r.At.ToMills(), r.App, r.Configuration.Version)).Should().Equal(
            (1_796_112_000_000, "AAPS", "3.4.0"), (1_796_115_600_000, "AAPS", "3.4.1"));
    }

    private static Settings Document(string version) => new()
    {
        Key = "aaps",
        AdditionalProperties = new()
        {
            ["signed"] = JsonSerializer.SerializeToElement(JsonSerializer.Serialize(new { signedAt = 1_796_112_000_000, runningConfig = new { version } })),
        },
    };
}
