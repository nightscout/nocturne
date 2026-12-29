using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// The profile switches an AID uploader sends through the V4 API, through
/// <see cref="UploadedProfileSwitches"/> over the real repository, <see cref="ProfileActivationWriter"/>
/// and <see cref="ProfileActivationResolver"/>.
/// </summary>
public sealed class UploadedProfileSwitchesTests : IDisposable
{
    private const string Uploader = "trio";
    private static readonly Guid TenantId = TestTenantCache.DefaultTenantId;
    private static readonly DateTime T0 = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly ProfileActivationRepository _repository;
    private readonly ProfileActivationResolver _resolver;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly UploadedProfileSwitches _uploaded;

    public UploadedProfileSwitchesTests()
    {
        _context = _db.CreateContext(TenantId);
        _repository = ProfileActivationTestDeps.Repository(_context);
        var therapy = new Mock<ITherapySettingsRepository>();
        therapy.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _resolver = new ProfileActivationResolver(
            _repository, new ProfileStoreTimelineSource(therapy.Object), TestTenantCache.Create(_memory),
            new ScheduleConvention());
        _uploaded = new UploadedProfileSwitches(
            _repository, ProfileActivationTestDeps.Writer(_repository),
            Mock.Of<IPatientDeviceRepository>(), Mock.Of<IPatientDeviceStamper>());
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        _memory.Dispose();
    }

    private static UpsertProfileActivationRequest Switch(
        string syncIdentifier, DateTime at, string profile, int? minutes = null, string dataSource = Uploader) => new()
    {
        Timestamp = at,
        DataSource = dataSource,
        SyncIdentifier = syncIdentifier,
        BaseProfileName = profile,
        DurationMinutes = minutes,
    };

    private async Task<ProfileActivation> UploadAsync(UpsertProfileActivationRequest request)
    {
        var result = await _uploaded.UpsertAsync(request, default);
        result.Activation.Should().NotBeNull($"the upload came to {result.Outcome}");
        return result.Activation!;
    }

    private async Task<ProfileActivation> ReadAsync(Guid id) =>
        (await _repository.GetIncludingDeletedAsync([id])).Single();

    private async Task<Guid?> AppliesAtAsync(DateTime at) =>
        (await _resolver.GetAtAsync(new DateTimeOffset(at).ToUnixTimeMilliseconds()))?.Activation.Id;

    /// <summary>A caller limited to recent history does not read the older switch its key names.</summary>
    [Fact]
    public async Task AKeyAnotherWriterHoldsIsRefusedWhenTheCallerCannotReadItsSwitch()
    {
        var activations = new Mock<IProfileActivationRepository>();
        activations.Setup(a => a.IsHeldByAnotherWriterAsync(Uploader, "switch-1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var uploaded = new UploadedProfileSwitches(
            activations.Object, ProfileActivationTestDeps.Writer(_repository),
            Mock.Of<IPatientDeviceRepository>(), Mock.Of<IPatientDeviceStamper>());

        (await uploaded.UpsertAsync(Switch("switch-1", T0, "Weekday"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.OwnedByAnother);

        activations.Verify(a => a.UpsertAsync(
            It.IsAny<ProfileActivation>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUploadIsARequestedUploaderActivationKeyedByItsSyncIdentifier()
    {
        var request = Switch("switch-1", T0, "Weekday");
        request.Percentage = 110;
        request.TimeshiftHours = -2;
        request.App = "Trio";
        request.EnteredBy = "Trio";
        request.Notes = "Scheduled";

        var written = await UploadAsync(request);

        var stored = await ReadAsync(written.Id);
        stored.Phase.Should().Be(ProfileActivationPhase.Requested);
        stored.Origin.Should().Be(ProfileActivationOrigin.Uploader);
        stored.DataSource.Should().Be(Uploader);
        stored.SyncIdentifier.Should().Be("switch-1");
        stored.LegacyId.Should().BeNull("an uploaded switch is not served on the treatments feeds");
        stored.StartTimestamp.Should().Be(T0);
        stored.BaseProfileName.Should().Be("Weekday");
        stored.Percentage.Should().Be(110);
        stored.TimeshiftMs.Should().Be(-2 * 3_600_000L);
        stored.RequestedDurationMs.Should().BeNull();
        stored.Snapshot.Should().BeNull("an uploaded switch resolves through the profile store");
        stored.App.Should().Be("Trio");
        stored.EnteredBy.Should().Be("Trio");
        stored.AdditionalProperties![ProfileActivation.NotesKey]!.ToString().Should().Be("Scheduled");
        ProfileActivationSource.IsNative(stored).Should().BeFalse();
    }

    [Fact]
    public async Task AResendUpdatesTheSwitchInPlace()
    {
        (await _uploaded.UpsertAsync(Switch("switch-1", T0, "Weekday"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.Created);
        var first = await ReadAsync((await _context.ProfileActivations.AsNoTracking().SingleAsync()).Id);

        var resent = await _uploaded.UpsertAsync(Switch("switch-1", T0, "Weekend"), default);

        resent.Outcome.Should().Be(UploadedProfileSwitchOutcome.Updated);
        resent.Activation!.Id.Should().Be(first.Id);
        (await _context.ProfileActivations.AsNoTracking().CountAsync()).Should().Be(1);
        (await ReadAsync(first.Id)).BaseProfileName.Should().Be("Weekend");
    }

    [Fact]
    public async Task AnIdenticalResendWritesNoRowVersion()
    {
        await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var before = await _context.ProfileActivations.AsNoTracking().SingleAsync();
        _context.ChangeTracker.Clear();

        (await _uploaded.UpsertAsync(Switch("switch-1", T0, "Weekday"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.Unchanged);

        (await _context.ProfileActivations.AsNoTracking().SingleAsync()).SysUpdatedAt.Should().Be(before.SysUpdatedAt);
    }

    [Fact]
    public async Task TheUploadersNextSwitchEndsTheOneBeforeAndApplies()
    {
        var first = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var second = await UploadAsync(Switch("switch-2", T0.AddHours(2), "Weekend"));

        (await ReadAsync(first.Id)).EndTimestamp.Should().Be(T0.AddHours(2));
        (await ReadAsync(second.Id)).EndTimestamp.Should().BeNull();
        (await AppliesAtAsync(T0.AddHours(1))).Should().Be(first.Id);
        (await AppliesAtAsync(T0.AddHours(3))).Should().Be(second.Id);
    }

    [Fact]
    public async Task ASwitchUploadedOutOfOrderIsEndedByTheLaterOne()
    {
        var later = await UploadAsync(Switch("switch-2", T0.AddHours(2), "Weekend"));
        var earlier = await UploadAsync(Switch("switch-1", T0, "Weekday"));

        (await ReadAsync(earlier.Id)).EndTimestamp.Should().Be(T0.AddHours(2));
        (await ReadAsync(later.Id)).EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task AnotherSourcesSwitchIsLeftRunning()
    {
        var other = await UploadAsync(Switch("switch-1", T0, "Weekday", dataSource: "another-uploader"));

        await UploadAsync(Switch("switch-1", T0.AddHours(2), "Weekend"));

        (await ReadAsync(other.Id)).EndTimestamp.Should().BeNull("each source's switches settle only one another");
    }

    [Fact]
    public async Task ATemporarySwitchRunsForItsLengthThenThePermanentOneAppliesAgain()
    {
        var permanent = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var temporary = await UploadAsync(Switch("switch-2", T0.AddHours(1), "Exercise", minutes: 60));

        (await ReadAsync(permanent.Id)).EndTimestamp.Should().BeNull("a temporary switch leaves the permanent one running");
        (await AppliesAtAsync(T0.AddMinutes(90))).Should().Be(temporary.Id);
        (await AppliesAtAsync(T0.AddMinutes(150))).Should().Be(permanent.Id);
    }

    [Fact]
    public async Task ASwitchTheOwnerDeletedIsNotUploadedAgain()
    {
        var written = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        await _repository.DeleteAsync(written.Id, WriteOrigin.Live);
        // As MutationAuditInterceptor marks a delete a person made; a system sweep does not block.
        var deleted = await _context.ProfileActivations.IgnoreQueryFilters().SingleAsync(a => a.Id == written.Id);
        _context.Entry(deleted).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await _uploaded.UpsertAsync(Switch("switch-1", T0, "Weekday"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.DeletedByOwner);
        (await _repository.GetByIdAsync(written.Id)).Should().BeNull();
    }

    [Fact]
    public async Task MovingASwitchsStartSettlesTheSwitchesAroundBothStarts()
    {
        var first = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var second = await UploadAsync(Switch("switch-2", T0.AddHours(2), "Weekend"));

        await UploadAsync(Switch("switch-2", T0.AddHours(4), "Weekend"));
        (await ReadAsync(first.Id)).EndTimestamp.Should().Be(T0.AddHours(4));
        (await AppliesAtAsync(T0.AddHours(3))).Should().Be(first.Id);

        await UploadAsync(Switch("switch-2", T0.AddHours(-1), "Weekend"));
        (await ReadAsync(first.Id)).EndTimestamp.Should().BeNull("nothing of its source starts after it now");
        (await ReadAsync(second.Id)).EndTimestamp.Should().Be(T0);
        (await AppliesAtAsync(T0.AddHours(3))).Should().Be(first.Id);
    }

    [Fact]
    public async Task ATemporarySwitchMadePermanentInPlaceEndsTheOneItRanOver()
    {
        var permanent = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var changed = await UploadAsync(Switch("switch-2", T0.AddHours(1), "Exercise", minutes: 60));

        await UploadAsync(Switch("switch-2", T0.AddHours(1), "Exercise"));

        (await ReadAsync(permanent.Id)).EndTimestamp.Should().Be(T0.AddHours(1));
        (await ReadAsync(changed.Id)).EndTimestamp.Should().BeNull();
        (await AppliesAtAsync(T0.AddHours(3))).Should().Be(changed.Id);
    }

    [Fact]
    public async Task AnEffectiveSwitchIsStoredAsTheUploaderReportedIt()
    {
        var request = Switch("switch-1", T0, "Weekday");
        request.Phase = ProfileActivationPhase.Effective;

        var written = await UploadAsync(request);

        (await ReadAsync(written.Id)).Phase.Should().Be(ProfileActivationPhase.Effective);
        (await AppliesAtAsync(T0.AddHours(1))).Should().Be(written.Id);
    }

    [Fact]
    public async Task AKeyNamingAnotherWritersActivationIsRefusedAndLeftAlone()
    {
        var connectors = await _repository.UpsertAsync(new ProfileActivation
        {
            DataSource = "glooko-connector",
            SyncIdentifier = "p-1",
            StartTimestamp = T0,
            Phase = ProfileActivationPhase.Effective,
            Origin = ProfileActivationOrigin.Connector,
            BaseProfileName = "Program A",
        }, WriteOrigin.Live);

        (await _uploaded.UpsertAsync(Switch("p-1", T0, "Weekday", dataSource: "glooko-connector"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.OwnedByAnother);
        (await _uploaded.DeleteAsync("glooko-connector", "p-1", default))
            .Should().Be(UploadedProfileSwitchOutcome.OwnedByAnother);

        var stored = await ReadAsync(connectors.Record.Id);
        stored.Origin.Should().Be(ProfileActivationOrigin.Connector);
        stored.BaseProfileName.Should().Be("Program A");
        (await _repository.FindBySyncIdentifierAsync("glooko-connector", "p-1")).Should().NotBeNull("it is still live");
    }

    [Fact]
    public async Task DeletingByKeySettlesAgainTheSwitchItEnded()
    {
        var first = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        await UploadAsync(Switch("switch-2", T0.AddHours(2), "Weekend"));

        (await _uploaded.DeleteAsync(Uploader, "switch-2", default)).Should().Be(UploadedProfileSwitchOutcome.Deleted);

        (await ReadAsync(first.Id)).EndTimestamp.Should().BeNull();
        (await AppliesAtAsync(T0.AddHours(3))).Should().Be(first.Id);
        (await _uploaded.DeleteAsync(Uploader, "switch-2", default)).Should().Be(UploadedProfileSwitchOutcome.NotFound);
    }

    [Fact]
    public async Task AResendKeepsTheDeviceTheSwitchWasAttributedTo()
    {
        var pump = new PatientDeviceEntity
        {
            Id = Guid.CreateVersion7(), DeviceCategory = nameof(DeviceCategory.InsulinPump), Manufacturer = "Acme",
            Model = "Pump One", IsCurrent = true,
        };
        _context.PatientDevices.Add(pump);
        await _context.SaveChangesAsync();
        var written = await UploadAsync(Switch("switch-1", T0, "Weekday"));
        var row = await _context.ProfileActivations.SingleAsync(a => a.Id == written.Id);
        row.PatientDeviceId = pump.Id;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await _uploaded.UpsertAsync(Switch("switch-1", T0, "Weekday"), default)).Outcome
            .Should().Be(UploadedProfileSwitchOutcome.Unchanged);
        await UploadAsync(Switch("switch-1", T0, "Weekend"));

        (await ReadAsync(written.Id)).PatientDeviceId.Should().Be(pump.Id);

        var cleared = Switch("switch-1", T0, "Weekend");
        cleared.PatientDeviceId = Guid.Empty;
        await UploadAsync(cleared);

        (await ReadAsync(written.Id)).PatientDeviceId.Should().BeNull();
        (await _uploaded.UpsertAsync(cleared, default)).Outcome.Should().Be(UploadedProfileSwitchOutcome.Unchanged);
    }
}
