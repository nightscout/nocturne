using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Platform;

/// <summary>
/// A clock face is a public link to the tenant's data, so each change a member makes to one is in
/// the mutation audit log under that member, as a share link's is.
/// </summary>
[Trait("Category", "Unit")]
public class ClockFaceServiceAuditTests : IDisposable
{
    private static readonly Guid MemberId = Guid.CreateVersion7();

    private readonly AuditEntityIdKey _key = new("test-instance-key-of-at-least-32-characters"u8);

    private readonly NocturneDbContext _db;
    private readonly ClockFaceService _service;

    public ClockFaceServiceAuditTests()
    {
        _db = TestDbContextFactory.CreateInMemoryContext(null, new MutationAuditInterceptor(_key));
        _db.AttributedTo(new MemberAuditContext());
        _db.TenantId = Guid.CreateVersion7();
        _service = new ClockFaceService(
            _db.AsFactory(),
            new SubjectRepository(_db.AsFactory(), AccountLinkRoutes.Off),
            TimeProvider.System,
            NullLogger<ClockFaceService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Creating_changing_and_deleting_a_face_are_each_recorded_under_the_member()
    {
        var face = await _service.CreateAsync(MemberId.ToString(), new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = new ClockFaceConfig { Settings = new ClockSettings { ShowAlerts = false } },
        });
        await _service.UpdateAsync(face.Id, MemberId.ToString(), new UpdateClockFaceRequest
        {
            Config = new ClockFaceConfig { Settings = new ClockSettings { ShowAlerts = true, AllowMarkSeen = true } },
        });
        await _service.DeleteAsync(face.Id, MemberId.ToString());

        var rows = await _db.MutationAuditLog.AsNoTracking().ToListAsync();

        rows.Select(r => r.Action).Should().BeEquivalentTo("create", "update", "delete");
        rows.Should().AllSatisfy(r =>
        {
            r.EntityType.Should().Be("ClockFace");
            r.EntityId.Should().Be(_key.Of("ClockFace", face.Id), "the face id is its public link");
            r.ActorSubjectId.Should().Be(MemberId);
            r.ActorName.Should().Be("Member");
        });

        var update = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rows.Single(r => r.Action == "update").ChangesJson!)!;
        update.Keys.Should().BeEquivalentTo("ConfigJson/settings/showAlerts", "ConfigJson/settings/allowMarkSeen");
        update["ConfigJson/settings/showAlerts"].GetProperty("new").GetString().Should().Be("true");

        var deleted = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rows.Single(r => r.Action == "delete").ChangesJson!)!;
        deleted["Name"].GetString().Should().Be("Bedside");
    }

    [Fact]
    public async Task Turning_on_acknowledge_and_snooze_from_the_clock_is_recorded_under_the_member()
    {
        var face = await _service.CreateAsync(MemberId.ToString(), new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = new ClockFaceConfig { Settings = new ClockSettings { ShowAlerts = true } },
        });

        await _service.UpdateAsync(face.Id, MemberId.ToString(), new UpdateClockFaceRequest
        {
            Config = new ClockFaceConfig
            {
                Settings = new ClockSettings { ShowAlerts = true, AllowAcknowledge = true, AllowSnooze = true },
            },
        });

        var update = await _db.MutationAuditLog.AsNoTracking().SingleAsync(r => r.Action == "update");
        update.ActorSubjectId.Should().Be(MemberId);
        update.EntityId.Should().Be(_key.Of("ClockFace", face.Id));
        var changes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(update.ChangesJson!)!;
        changes.Keys.Should().BeEquivalentTo("ConfigJson/settings/allowAcknowledge", "ConfigJson/settings/allowSnooze");
        changes["ConfigJson/settings/allowAcknowledge"].GetProperty("old").GetString().Should().Be("false");
        changes["ConfigJson/settings/allowAcknowledge"].GetProperty("new").GetString().Should().Be("true");
    }

    [Fact]
    public async Task Renaming_a_face_alone_records_only_its_name()
    {
        var face = await _service.CreateAsync(MemberId.ToString(), new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = new ClockFaceConfig(),
        });

        await _service.UpdateAsync(face.Id, MemberId.ToString(), new UpdateClockFaceRequest { Name = "Kitchen" });

        var update = await _db.MutationAuditLog.AsNoTracking().SingleAsync(r => r.Action == "update");
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(update.ChangesJson!)!
            .Keys.Should().Equal("Name");
    }

    private sealed class MemberAuditContext : IAuditContext
    {
        public Guid? SubjectId => MemberId;
        public string? SubjectName => "Member";
        public string? AuthType => "SessionCookie";
        public string? IpAddress => null;
        public Guid? TokenId => null;
        public string? TraceId => null;
        public string? Endpoint => "PUT /api/v4/clockfaces";
        public bool IsSystem => false;
    }
}
