using FluentAssertions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Npgsql;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Platform;

[Trait("Category", "Unit")]
public class ClockFaceServiceTests
{
    private readonly NocturneDbContext _db = TestDbContextFactory.CreateInMemoryContext();
    private readonly ClockFaceService _service;

    public ClockFaceServiceTests()
    {
        _db.TenantId = Guid.NewGuid();
        _service = new ClockFaceService(_db.AsFactory(), new SubjectRepository(_db.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, NullLogger<ClockFaceService>.Instance);
    }

    private Guid AddSubject(string? preferences)
    {
        var id = Guid.CreateVersion7();
        _db.Subjects.Add(new SubjectEntity { Id = id, Name = "Creator", Preferences = preferences });
        _db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task A_face_created_without_a_config_starts_with_its_creators_preferences()
    {
        var creator = AddSubject("""{ "glucoseUnits": "mmol", "timeFormat": "24" }""");

        var face = await _service.CreateAsync(creator.ToString(), new CreateClockFaceRequest { Name = "Bedside" });
        var stored = await _service.GetByIdAsync(face.Id);

        stored!.Config.Settings.GlucoseUnits.Should().Be("mmol");
        stored.Config.Settings.TimeFormat.Should().Be("24");
        stored.Config.Rows.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_creator_with_no_preferences_gets_mgdl_and_12_hour()
    {
        var creator = AddSubject(null);

        var starter = await _service.GetStarterConfigAsync(creator.ToString());

        starter.Settings.GlucoseUnits.Should().Be("mg/dl");
        starter.Settings.TimeFormat.Should().Be("12");
    }

    [Fact]
    public async Task A_face_created_with_a_config_keeps_it()
    {
        var creator = AddSubject("""{ "glucoseUnits": "mmol", "timeFormat": "24" }""");
        var config = new ClockFaceConfig
        {
            Rows = [new ClockRow { Elements = [new ClockElement { Type = "time" }] }],
            Settings = new ClockSettings { GlucoseUnits = "mg/dl", TimeFormat = "12" },
        };

        var face = await _service.CreateAsync(
            creator.ToString(), new CreateClockFaceRequest { Name = "Bedside", Config = config });
        var stored = await _service.GetByIdAsync(face.Id);

        stored!.Config.Settings.GlucoseUnits.Should().Be("mg/dl");
        stored.Config.Rows.Single().Elements.Single().Type.Should().Be("time");
    }

    /// <summary>Hands out no context: opening one throws the given failure.</summary>
    internal sealed class FailingContexts(Exception failure) : SingleReaderDbContextFactory
    {
        public int Opened { get; private set; }

        public override ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default)
        {
            Opened++;
            throw failure;
        }
    }

    private ClockFaceService ServiceOver(
        INocturneDbContextFactory contexts, ILogger<ClockFaceService> logger, TimeProvider? time = null) =>
        new(contexts, new SubjectRepository(_db.AsFactory(), AccountLinkRoutes.Off), time ?? TimeProvider.System, logger);

    private static void VerifyLoggedOnce<TException>(Mock<ILogger<ClockFaceService>> logger) where TException : Exception =>
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                It.IsAny<TException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

    [Fact]
    public async Task A_heartbeat_the_database_refuses_after_its_retries_is_logged_not_thrown()
    {
        var logger = new Mock<ILogger<ClockFaceService>>();
        var unreachable = new SuppliedContextFactory(() => TestContexts.Context(
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2", Guid.NewGuid(),
            npgsql: o => o.EnableRetryOnFailure(0, TimeSpan.Zero, null)));

        await ServiceOver(unreachable, logger.Object)
            .Invoking(s => s.RecordHeartbeatAsync(new ClockFace { Id = Guid.NewGuid() }, visible: true))
            .Should().NotThrowAsync();

        VerifyLoggedOnce<RetryLimitExceededException>(logger);
    }

    [Fact]
    public async Task A_heartbeat_the_database_refuses_directly_is_logged_not_thrown()
    {
        var logger = new Mock<ILogger<ClockFaceService>>();

        await ServiceOver(new FailingContexts(new NpgsqlException("refused")), logger.Object)
            .Invoking(s => s.RecordHeartbeatAsync(new ClockFace { Id = Guid.NewGuid() }, visible: false))
            .Should().NotThrowAsync();

        VerifyLoggedOnce<NpgsqlException>(logger);
    }

    [Fact]
    public async Task A_heartbeat_ef_refuses_is_logged_not_thrown()
    {
        var logger = new Mock<ILogger<ClockFaceService>>();

        await ServiceOver(new FailingContexts(new InvalidOperationException("transient failure")), logger.Object)
            .Invoking(s => s.RecordHeartbeatAsync(new ClockFace { Id = Guid.NewGuid() }, visible: true))
            .Should().NotThrowAsync();

        VerifyLoggedOnce<InvalidOperationException>(logger);
    }

    [Fact]
    public async Task A_cancelled_heartbeat_is_not_swallowed()
    {
        var logger = new Mock<ILogger<ClockFaceService>>();

        await ServiceOver(new FailingContexts(new OperationCanceledException()), logger.Object)
            .Invoking(s => s.RecordHeartbeatAsync(new ClockFace { Id = Guid.NewGuid() }, visible: true))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_heartbeat_that_would_change_nothing_opens_no_context()
    {
        var contexts = new FailingContexts(new InvalidOperationException("opened"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 10, TimeSpan.Zero));
        var seen = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);

        await ServiceOver(contexts, NullLogger<ClockFaceService>.Instance, time)
            .RecordHeartbeatAsync(new ClockFace { Id = Guid.NewGuid(), LastSeenAt = seen, LastVisibleAt = seen }, visible: true);

        contexts.Opened.Should().Be(0);
    }
}
