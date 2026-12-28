using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A treatment deleted through <see cref="TreatmentService"/> against Postgres removes the copy
/// write-back left upstream only when upstream accepted a send of it, so a record written while
/// write-back was off, whose every send failed, or that was only imported keeps whatever upstream
/// holds under its id. Every treatment here is years old: Nightscout's treatment finds default to the
/// last four days.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class TreatmentWriteBackDeleteIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string UpstreamUrl = "https://nightscout.example.com";
    private const string AnotherClient = "another-client";

    /// <summary>One breaker for every request of a test, as the process holds one.</summary>
    private readonly NightscoutCircuitBreaker _breaker = new(TimeProvider.System);

    /// <summary>A slot no other test writes a bolus into, since the fixture's tenant is shared.</summary>
    private static DateTimeOffset UniqueSlot() =>
        new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(Random.Shared.Next(0, 150_000) * 20 + 7);

    private static string At(DateTimeOffset slot) => slot.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:treatment-write-back-delete");

    private Task<T> WithWriteBackAsync<T>(
        HttpMessageHandler upstream, Func<ITreatmentService, Task<T>> act, bool writeBackEnabled = true) =>
        WithWriteBackAsync(upstream, (ITreatmentService service, IServiceProvider _) => act(service), writeBackEnabled);

    private Task<T> WithWriteBackAsync<T>(
        HttpMessageHandler upstream, Func<ITreatmentService, IServiceProvider, Task<T>> act, bool writeBackEnabled = true) =>
        WithWriteBackAsync(upstream, (NightscoutTreatmentWriteBackSink sink, IServiceProvider services) => act(
            ActivatorUtilities.CreateInstance<TreatmentService>(services, (IDataEventSink<Treatment>)sink, (ITreatmentUpstreamDeletion)sink),
            services), writeBackEnabled);

    private async Task<T> WithWriteBackAsync<T>(
        HttpMessageHandler upstream, Func<NightscoutTreatmentWriteBackSink, IServiceProvider, Task<T>> act, bool writeBackEnabled = true)
    {
        await using var scope = OpenTenantScope();

        return await act(Sink(upstream, scope.ServiceProvider, writeBackEnabled), scope.ServiceProvider);
    }

    private NightscoutTreatmentWriteBackSink Sink(HttpMessageHandler upstream, IServiceProvider services, bool writeBackEnabled = true)
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NightscoutConnectorConfiguration
        {
            Url = UpstreamUrl,
            ApiSecret = "integration-secret-0001",
            WriteBackEnabled = writeBackEnabled,
            WriteBackBatchSize = 50,
        });
        return new NightscoutTreatmentWriteBackSink(
            new HttpClient(upstream, disposeHandler: false),
            loader.Object,
            _breaker,
            Mock.Of<ITenantAccessor>(),
            services.GetRequiredService<IWriteBackSentRecords>(),
            NullLogger<NightscoutTreatmentWriteBackSink>.Instance);
    }

    private Task CreateAsync(HttpMessageHandler upstream, Treatment treatment, bool writeBackEnabled = true) =>
        WithWriteBackAsync(upstream, async s =>
        {
            await s.CreateTreatmentsAsync([treatment]);
            return true;
        }, writeBackEnabled);

    private static Treatment Bolus(string legacyId, DateTimeOffset slot) => new()
    {
        Id = legacyId,
        EventType = "Correction Bolus",
        Insulin = 0.7,
        CreatedAt = At(slot),
        DataSource = "careportal",
    };

    /// <summary>An upstream holding another client's dose, which no delete here may remove.</summary>
    private static FakeNightscoutTreatments Upstream(DateTimeOffset slot)
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        upstream.Seed(new JsonObject
        {
            ["_id"] = MongoObjectId.NewObjectId(),
            ["identifier"] = AnotherClient,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 0.3,
            ["created_at"] = At(slot.AddMinutes(5)),
        }, asObjectId: true);
        return upstream;
    }

    /// <summary>Stores a copy under <paramref name="identifier"/>, as a client other than write-back could.</summary>
    private static void Hold(FakeNightscoutTreatments upstream, string identifier, DateTimeOffset at) =>
        upstream.Seed(new JsonObject
        {
            ["_id"] = MongoObjectId.NewObjectId(),
            ["identifier"] = identifier,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 0.7,
            ["created_at"] = At(at),
        }, asObjectId: true);

    /// <summary>Stamps each of <paramref name="legacyIds"/> as write-back stamps a record once upstream accepts it.</summary>
    private async Task UpstreamAcceptedAsync(params string[] legacyIds)
    {
        await using var scope = OpenTenantScope();
        await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
            [.. legacyIds.Select(id => new WriteBackSentRecord(id, null, [WriteBackFingerprint.Of(new Treatment { Id = id })]))]);
    }

    /// <summary>
    /// A meal whose bolus and carbs hold different legacy ids, each stored by a live write, as a
    /// connector or an uploader that sends the halves apart leaves it.
    /// </summary>
    /// <returns>The bolus's id, which names the meal.</returns>
    private async Task<Guid> StoreMealAsync(
        DateTimeOffset slot, string bolusLegacyId, string carbsLegacyId, string carbsSource = "careportal")
    {
        await using var scope = OpenTenantScope();
        var correlation = Guid.CreateVersion7();
        var bolus = await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
        {
            Timestamp = slot.UtcDateTime,
            Insulin = 2,
            LegacyId = bolusLegacyId,
            CorrelationId = correlation,
            DataSource = "careportal",
        }, WriteOrigin.Live);
        await scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>().CreateAsync(new CarbIntake
        {
            Timestamp = slot.UtcDateTime,
            Carbs = 30,
            LegacyId = carbsLegacyId,
            CorrelationId = correlation,
            DataSource = carbsSource,
        }, WriteOrigin.Live);
        return bolus.Id;
    }

    private static IEnumerable<string?> Identifiers(FakeNightscoutTreatments upstream) =>
        upstream.Documents.Select(d => (string?)d.Document["identifier"]);

    private static int Deletes(FakeNightscoutTreatments upstream) => upstream.Writes.Count(m => m == HttpMethod.Delete);

    private Task<bool> DeleteAsync(FakeNightscoutTreatments upstream, string id) =>
        WithWriteBackAsync(upstream, s => s.DeleteTreatmentAsync(id));

    /// <summary>A request of a credential that names no person, which is not the system's.</summary>
    private Task<bool> DeleteAsACallerAsync(HttpMessageHandler upstream, string id) =>
        WithWriteBackAsync(upstream, (ITreatmentService service, IServiceProvider services) =>
        {
            var audit = (AuditContext)services.GetRequiredService<IAuditContext>();
            (audit.IsSystem, audit.AuthType) = (false, "ApiSecret");
            return service.DeleteTreatmentAsync(id);
        });

    /// <summary>The V4 delete of one record, by a credential that names no person.</summary>
    private async Task DeleteBolusAsACallerAsync(Guid id)
    {
        await using var scope = OpenTenantScope();
        var audit = (AuditContext)scope.ServiceProvider.GetRequiredService<IAuditContext>();
        (audit.IsSystem, audit.AuthType) = (false, "ApiSecret");
        await scope.ServiceProvider.GetRequiredService<IBolusRepository>().DeleteAsync(id, WriteOrigin.Live);
    }

    private async Task EditAsync(HttpMessageHandler upstream, string legacyId, DateTimeOffset slot, double insulin)
    {
        var edit = Bolus(legacyId, slot);
        edit.Insulin = insulin;
        (await WithWriteBackAsync(upstream, s => s.UpdateTreatmentAsync(legacyId, edit))).Should().NotBeNull();
    }

    private async Task<List<double>> LiveInsulinAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Boluses.Where(b => b.LegacyId == legacyId).Select(b => b.Insulin).ToListAsync();
    }

    /// <summary>
    /// No send of the dose was accepted when the delete asked what upstream holds, so the delete removes nothing and
    /// the upload removes what it left. A pull of the copy, read while upstream held it, does not store the dose again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadDeletedDuringItsSend_LeavesNoCopyUpstream_AndIsNotPulledBack(bool onceUpstreamHoldsIt)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);

        await CreateAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt, async () => (await DeleteAsACallerAsync(upstream, legacyId)).Should().BeTrue()),
            Bolus(legacyId, slot));

        Identifiers(upstream).Should().Equal(AnotherClient);
        await PullAsync(upstream, new JsonObject
        {
            ["_id"] = legacyId,
            ["identifier"] = legacyId,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 0.7,
            ["created_at"] = At(slot),
        });
        (await LiveInsulinAsync(legacyId)).Should().BeEmpty();
    }

    /// <summary>The delete removes the copy, and the edit, which found it before that, then stores it again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditDeletedDuringItsSend_LeavesNoCopyUpstream(bool onceUpstreamHoldsIt)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));

        await EditAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt, async () => (await DeleteAsACallerAsync(upstream, legacyId)).Should().BeTrue()),
            legacyId, slot, 1.2);

        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    [Fact]
    public async Task AnEditAnotherEditOvertakesDuringItsSend_LeavesUpstreamWithWhatIsStored()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));

        await EditAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt: false, () => EditAsync(upstream, legacyId, slot, 3)),
            legacyId, slot, 1.2);

        (await LiveInsulinAsync(legacyId)).Should().Equal(3);
        upstream.Documents.Select(d => d.Document).Single(d => (string?)d["identifier"] == legacyId)["insulin"]!.GetValue<double>()
            .Should().Be(3);
    }

    /// <summary>
    /// The meal goes as one document under its bolus's id, and the carbs hold another. Once the bolus is deleted the carbs
    /// go under theirs, so the document of the meal would count them twice.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMealWhoseBolusIsDeletedDuringItsSend_LeavesItsCarbsOnceUpstream(bool onceUpstreamHoldsIt)
    {
        var slot = UniqueSlot();
        var (bolusId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var bolus = await StoreMealAsync(slot, bolusId, carbsId);
        var upstream = Upstream(slot);
        await using var scope = OpenTenantScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IBolusRepository>().GetByIdAsync(bolus);

        await WithWriteBackAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt, () => DeleteBolusAsACallerAsync(bolus)),
            async (NightscoutTreatmentWriteBackSink sink, IServiceProvider services) =>
            {
                var changes = ActivatorUtilities.CreateInstance<V4TreatmentChanges>(services);
                changes.Begin();
                changes.Regrouped(stored!, null);
                await ActivatorUtilities.CreateInstance<V4TreatmentWrites>(services, (ITreatmentUpstream)sink).SendAsync(changes);
                return true;
            });

        Identifiers(upstream).Should().BeEquivalentTo([carbsId, AnotherClient]);
        upstream.Documents.Select(d => d.Document).Single(d => (string?)d["identifier"] == carbsId)["carbs"]!.GetValue<double>().Should().Be(30);
    }

    /// <summary>The copies Tidepool holds of a meal are all in its group, and only what reads show is sent.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public async Task AnEditOfAMealThatTidepoolHoldsSeveralTimes_IsOneDocumentUpstream(int copies, bool v4)
    {
        var slot = UniqueSlot();
        var group = Guid.CreateVersion7();
        string[] ids = [.. Enumerable.Range(0, copies).Select(_ => $"tidepool_{Guid.NewGuid():N}")];
        await using (var scope = OpenTenantScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            (await treatments.PublishBolusesAsync(
                [.. ids.Select(id => new Bolus { Timestamp = slot.UtcDateTime, Insulin = 2, LegacyId = id, SyncIdentifier = id, CorrelationId = group })],
                DataSources.TidepoolConnector, WriteOrigin.Live)).Should().BeTrue();
            (await treatments.PublishCarbIntakesAsync(
                [.. ids.Select(id => new CarbIntake { Timestamp = slot.UtcDateTime, Carbs = 45, LegacyId = id + "f", SyncIdentifier = id + "f", CorrelationId = group })],
                DataSources.TidepoolConnector, WriteOrigin.Live)).Should().BeTrue();
        }

        var upstream = Upstream(slot);
        await WithWriteBackAsync(upstream, async (NightscoutTreatmentWriteBackSink sink, IServiceProvider services) =>
        {
            var audit = (AuditContext)services.GetRequiredService<IAuditContext>();
            (audit.IsSystem, audit.AuthType, audit.SubjectId) = (false, "SessionCookie", Fixture.OwnerSubjectId);
            var carbs = services.GetRequiredService<ICarbIntakeRepository>();
            var shown = (await carbs.GetAsync(slot.AddMinutes(-1).UtcDateTime, slot.AddMinutes(1).UtcDateTime, null, null)).Should().ContainSingle().Subject;
            if (v4)
            {
                shown.Carbs = 50;
                var changes = ActivatorUtilities.CreateInstance<V4TreatmentChanges>(services);
                changes.Begin();
                changes.Regrouped(await carbs.UpdateAsync(shown.Id, shown, WriteOrigin.Live), null);
                await ActivatorUtilities.CreateInstance<V4TreatmentWrites>(services, (ITreatmentUpstream)sink).SendAsync(changes);
                return true;
            }

            var service = ActivatorUtilities.CreateInstance<TreatmentService>(services, (IDataEventSink<Treatment>)sink, (ITreatmentUpstreamDeletion)sink);
            var bolus = (await services.GetRequiredService<IBolusRepository>().GetByCorrelationIdsAsync([group])).MinBy(b => b.CreatedAt)!;
            var served = (await service.GetTreatmentByIdAsync(bolus.LegacyId!))!;
            served.Carbs = 50;
            return await service.UpdateTreatmentAsync(served.Id!, served) is not null;
        });

        upstream.Documents.Where(d => (string?)d.Document["identifier"] != AnotherClient)
            .Select(d => ((double?)d.Document["insulin"], (double?)d.Document["carbs"])).Should().Equal((2, 50));
    }

    /// <summary>
    /// A V4 edit moves uploaded carbs into a meal while their POST is on its way, and finds no document of theirs to
    /// absorb. The POST then lands, so the upload has to take it back out.
    /// </summary>
    [Fact]
    public async Task CarbsThatJoinAMealBeforeTheirUploadLands_CountOnceUpstream()
    {
        var slot = UniqueSlot();
        var (bolusId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var group = Guid.CreateVersion7();
        await using (var scope = OpenTenantScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
            {
                Timestamp = slot.UtcDateTime,
                Insulin = 2,
                LegacyId = bolusId,
                CorrelationId = group,
                DataSource = "careportal",
            }, WriteOrigin.Live);
        }

        var upstream = Upstream(slot);
        await WithWriteBackAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt: false, () => JoinAsync(upstream, carbsId, group)),
            async (NightscoutTreatmentWriteBackSink sink, IServiceProvider services) =>
            {
                var meals = ActivatorUtilities.CreateInstance<V4TreatmentChanges>(
                    services, (IServiceScopeFactory)new ScopesSendingTo(services.GetRequiredService<IServiceScopeFactory>(), inner => Sink(upstream, inner)));
                await ActivatorUtilities.CreateInstance<TreatmentService>(
                        services, (IDataEventSink<Treatment>)sink, (ITreatmentUpstreamDeletion)sink, meals)
                    .CreateTreatmentsAsync(
                    [
                        new Treatment { Id = carbsId, EventType = "Carb Correction", Carbs = 30, CreatedAt = At(slot), DataSource = "careportal" },
                    ]);
                return true;
            });

        Identifiers(upstream).Should().BeEquivalentTo([bolusId, AnotherClient]);
        upstream.Documents.Sum(d => d.Document["carbs"]?.GetValue<double>() ?? 0).Should().Be(30);
    }

    /// <summary>The V4 edit that gives stored carbs a correlation, sent as its request sends it.</summary>
    private async Task JoinAsync(HttpMessageHandler upstream, string carbsId, Guid group)
    {
        await using var scope = OpenTenantScope();
        var repository = scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>();
        var carbs = (await repository.GetByLegacyIdAsync(carbsId))!;
        carbs.CorrelationId = group;
        await repository.UpdateAsync(carbs.Id, carbs, WriteOrigin.Live);
        var changes = ActivatorUtilities.CreateInstance<V4TreatmentChanges>(scope.ServiceProvider);
        changes.Begin();
        changes.Regrouped(carbs, null);
        await ActivatorUtilities.CreateInstance<V4TreatmentWrites>(
            scope.ServiceProvider, (ITreatmentUpstream)Sink(upstream, scope.ServiceProvider)).SendAsync(changes);
    }

    /// <summary>The scopes of <paramref name="scopes"/>, whose <see cref="V4TreatmentWrites"/> sends to <paramref name="sink"/>.</summary>
    private sealed class ScopesSendingTo(IServiceScopeFactory scopes, Func<IServiceProvider, ITreatmentUpstream> sink) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(scopes.CreateScope(), sink);

        private sealed class Scope(IServiceScope scope, Func<IServiceProvider, ITreatmentUpstream> sink) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type type) => type == typeof(V4TreatmentWrites)
                ? ActivatorUtilities.CreateInstance<V4TreatmentWrites>(scope.ServiceProvider, sink(scope.ServiceProvider))
                : scope.ServiceProvider.GetService(type);

            public void Dispose() => scope.Dispose();
        }
    }

    /// <summary>A document sent with <c>isValid: false</c> is deleted by the system. No send of the dose was accepted by then.</summary>
    [Fact]
    public async Task AnUploadTakenBackDuringItsSend_LeavesNoCopyUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);

        await CreateAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt: true, async () =>
            {
                var invalid = Bolus(legacyId, slot);
                invalid.IsValid = false;
                await WithWriteBackAsync(upstream, s => s.UpdateTreatmentAsync(legacyId, invalid));
            }),
            Bolus(legacyId, slot));

        (await LiveInsulinAsync(legacyId)).Should().BeEmpty();
        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    /// <summary>
    /// The removal took the copy, so a restore of the deleted row reads as a record that upstream does not hold: its edit
    /// is stored upstream once, and its delete removes that copy.
    /// </summary>
    [Fact]
    public async Task AnUploadDeletedDuringItsSend_ThenRestored_IsStoredUpstreamByItsEdit_AndDeletedThere()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(
            new DuringTheFirstWrite(upstream, onceUpstreamHoldsIt: true, () => DeleteAsACallerAsync(upstream, legacyId)),
            Bolus(legacyId, slot));

        await using (var scope = OpenTenantScope())
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var id = await db.Boluses.IncludingDeleted().Where(b => b.LegacyId == legacyId).Select(b => b.Id).SingleAsync();
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>().RestoreAsync(id, WriteOrigin.Live);
        }
        WriteBackFingerprint.SendAccepted(await KeptAsync(legacyId)).Should().BeFalse();

        await EditAsync(upstream, legacyId, slot, 1.2);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);

        (await DeleteAsACallerAsync(upstream, legacyId)).Should().BeTrue();
        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    /// <summary>The upstream accepts nothing, so nothing is kept and nothing is there to remove.</summary>
    [Fact]
    public async Task AnUploadRefusedUpstream_DeletedDuringItsSend_SendsNoDelete()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);

        await CreateAsync(
            new DuringTheFirstWrite(new RefusingWrites(upstream), onceUpstreamHoldsIt: false, () => DeleteAsACallerAsync(upstream, legacyId)),
            Bolus(legacyId, slot));

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    [Fact]
    public async Task ATreatmentUpstreamAccepted_DeletedByItsId_LosesItsCopyUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    [Fact]
    public async Task ATreatmentWrittenLiveWhileWriteBackWasOff_DeletedWithItOn_SendsNothingUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot), writeBackEnabled: false);
        Hold(upstream, legacyId, slot);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);
    }

    [Fact]
    public async Task ATreatmentWhoseSendUpstreamRefused_DeletedByItsId_SendsNothingUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        await CreateAsync(new Refusing(), Bolus(legacyId, slot));
        var upstream = Upstream(slot);
        Hold(upstream, legacyId, slot);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);
    }

    [Fact]
    public async Task ATreatmentOnlyImported_DeletedByItsId_SendsNothingUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        Hold(upstream, legacyId, slot);
        await WithWriteBackAsync(upstream, async s =>
        {
            (await s.ImportTreatmentsAsync([Bolus(legacyId, slot)])).CreatedRecords.Should().NotBeEmpty();
            return true;
        });

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);
    }

    /// <summary>
    /// A record a migration imported, then edited in Nocturne, was written upstream by that edit onto
    /// the uploader's document. Once upstream accepts the edit the record counts as sent, so its delete
    /// removes that document. One that kept its uploader's source counts as a direct upload: only a copy that holds
    /// the legacy id as its <c>identifier</c> goes.
    /// </summary>
    [Theory]
    [InlineData(DataSources.NightscoutApiImport, true)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    [InlineData("careportal", true)]
    [InlineData("careportal", false)]
    public async Task AnImportedTreatmentEditedAndWrittenBack_DeletedByItsId_LosesTheCopyHeldUnderItsId(string source, bool heldUnderIdentifier)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        HoldUploadersDocument(upstream, legacyId, slot, heldUnderIdentifier);
        await WithWriteBackAsync(upstream, async s =>
        {
            var imported = Bolus(legacyId, slot);
            imported.DataSource = source;
            (await s.ImportTreatmentsAsync([imported])).CreatedRecords.Should().NotBeEmpty();
            var edit = Bolus(legacyId, slot);
            edit.DataSource = source;
            edit.Insulin = 1.2;
            (await s.UpdateTreatmentAsync(legacyId, edit)).Should().NotBeNull();
            return true;
        });
        upstream.Documents.Should().HaveCount(2);

        (await DeleteAsACallerAsync(upstream, legacyId)).Should().BeTrue();

        Identifiers(upstream).Should().BeEquivalentTo(heldUnderIdentifier || source != "careportal" ? [AnotherClient] : [null, AnotherClient]);
    }

    /// <summary>
    /// The same record, whose edit upstream refused. The edit found the uploader's document and keeps it as
    /// the copy it was to replace, so a pull of it is an echo, but upstream accepted no send of the record:
    /// the document is still the uploader's, and the delete leaves it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImportedTreatmentWhoseEditUpstreamRefused_DeletedByItsId_SendsNothingUpstream(bool heldUnderIdentifier)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await ImportAndRefuseAnEditAsync(upstream, legacyId, slot, heldUnderIdentifier);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo(heldUnderIdentifier ? [legacyId, AnotherClient] : [null, AnotherClient]);
    }

    /// <summary>
    /// The same record, changed at Nightscout after the edit was refused. The pull applies the change, but
    /// Nocturne wrote none of it, so upstream has still accepted no send of the record, and the delete leaves
    /// the document.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImportedTreatmentWhoseEditUpstreamRefused_ThenChangedThereAndPulled_DeletedByItsId_SendsNothingUpstream(
        bool heldUnderIdentifier)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await ImportAndRefuseAnEditAsync(upstream, legacyId, slot, heldUnderIdentifier);
        var held = upstream.Documents.Select(d => d.Document).Single(d => (string?)d["identifier"] != AnotherClient);
        held["insulin"] = 2.5;

        (await PullAsync(upstream, held)).Should().BeTrue();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.Boluses.Where(b => b.LegacyId == legacyId).Select(b => b.Insulin).SingleAsync()).Should().Be(2.5);
        WriteBackFingerprint.SendAccepted(await KeptAsync(legacyId)).Should().BeFalse();

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo(heldUnderIdentifier ? [legacyId, AnotherClient] : [null, AnotherClient]);
    }

    /// <summary>
    /// Imports the uploader's document under <paramref name="legacyId"/> and edits it in Nocturne, an edit
    /// upstream refuses, which keeps the document it was to replace.
    /// </summary>
    private async Task ImportAndRefuseAnEditAsync(
        FakeNightscoutTreatments upstream, string legacyId, DateTimeOffset slot, bool heldUnderIdentifier)
    {
        HoldUploadersDocument(upstream, legacyId, slot, heldUnderIdentifier);
        await WithWriteBackAsync(upstream, async s =>
        {
            (await s.ImportTreatmentsAsync([Bolus(legacyId, slot)])).CreatedRecords.Should().NotBeEmpty();
            return true;
        });
        await WithWriteBackAsync(new RefusingWrites(upstream), async s =>
        {
            var edit = Bolus(legacyId, slot);
            edit.Insulin = 1.2;
            (await s.UpdateTreatmentAsync(legacyId, edit)).Should().NotBeNull();
            return true;
        });
        (await KeptAsync(legacyId)).Should().NotBeNull("the edit keeps the document it was to replace");
    }

    /// <summary>Publishes <paramref name="served"/> as the Nightscout connector's pull does.</summary>
    private Task<bool> PullAsync(FakeNightscoutTreatments upstream, JsonObject served)
    {
        var pulled = JsonSerializer.Deserialize<Treatment>(served.ToJsonString(), UpstreamIdentityJson.ReadOptions)!;
        pulled.UpstreamIdentifier = (string?)served["identifier"];
        pulled.DataSource = DataSources.NightscoutConnector;
        return WithWriteBackAsync(upstream, (ITreatmentService service, IServiceProvider services) =>
            ConnectorStoreFailures<ITreatmentPublisher>.Over(ActivatorUtilities.CreateInstance<TreatmentPublisher>(services, service))
                .PublishTreatmentsAsync([pulled], DataSources.NightscoutConnector, WriteOrigin.Live));
    }

    /// <summary>Stores the document an uploader posted under <paramref name="legacyId"/>, with or without an <c>identifier</c>.</summary>
    private static void HoldUploadersDocument(FakeNightscoutTreatments upstream, string legacyId, DateTimeOffset slot, bool heldUnderIdentifier)
    {
        var original = new JsonObject
        {
            ["_id"] = legacyId,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 0.7,
            ["created_at"] = At(slot),
        };
        if (heldUnderIdentifier)
            original["identifier"] = legacyId;
        upstream.Seed(original, asObjectId: true);
    }

    /// <summary>What the bolus row of <paramref name="legacyId"/> keeps of write-back's sends.</summary>
    private async Task<string?> KeptAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Boluses.Where(b => b.LegacyId == legacyId).Select(b => b.WriteBackSentFingerprint).SingleAsync();
    }

    [Fact]
    public async Task ATreatmentUpstreamAccepted_DeletedByAFilter_SendsNothingUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));

        var deleted = await WithWriteBackAsync(upstream, s => s.DeleteTreatmentsAsync(
            $"find[eventType]=Correction Bolus&find[created_at][$gte]={At(slot)}&find[created_at][$lte]={At(slot)}"));

        deleted.Should().Be(1);
        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);
    }

    [Fact]
    public async Task AMealWhoseHalvesUpstreamEachAccepted_DeletedByItsId_LosesBothCopiesUpstream()
    {
        var slot = UniqueSlot();
        var (bolusId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var meal = await StoreMealAsync(slot, bolusId, carbsId);
        await UpstreamAcceptedAsync(bolusId, carbsId);
        var upstream = Upstream(slot);
        Hold(upstream, bolusId, slot);
        Hold(upstream, carbsId, slot.AddMinutes(1));

        (await DeleteAsync(upstream, MongoObjectId.FromGuid(meal))).Should().BeTrue();

        Identifiers(upstream).Should().Equal(AnotherClient);
    }

    [Fact]
    public async Task AMealOfWhichUpstreamAcceptedOnlyTheCarbs_DeletedByItsId_KeepsTheBolusCopyUpstream()
    {
        var slot = UniqueSlot();
        var (bolusId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var meal = await StoreMealAsync(slot, bolusId, carbsId);
        await UpstreamAcceptedAsync(carbsId);
        var upstream = Upstream(slot);
        Hold(upstream, bolusId, slot);
        Hold(upstream, carbsId, slot.AddMinutes(1));

        (await DeleteAsync(upstream, MongoObjectId.FromGuid(meal))).Should().BeTrue();

        Identifiers(upstream).Should().BeEquivalentTo([bolusId, AnotherClient]);
    }

    /// <summary>
    /// The copy the first record left upstream was removed with it. What upstream holds under the id
    /// after that is not one write-back wrote, though the first record's tombstone still holds its send.
    /// </summary>
    [Fact]
    public async Task ATreatmentRecreatedUnderTheIdOfOneUpstreamAccepted_NeverSentItself_DeletedByItsId_SendsNothingUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));
        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();
        Deletes(upstream).Should().Be(1);
        await CreateAsync(upstream, Bolus(legacyId, slot), writeBackEnabled: false);
        Hold(upstream, legacyId, slot);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(1);
        Identifiers(upstream).Should().BeEquivalentTo([legacyId, AnotherClient]);
    }

    /// <summary>The delete takes all that is stored under the id, so the document of the note goes with the note.</summary>
    [Fact]
    public async Task ATreatmentNeverSent_WhoseIdANoteUpstreamAcceptedHolds_DeletedByItsId_LosesTheNotesCopy()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        await using (var scope = OpenTenantScope())
        {
            await scope.ServiceProvider.GetRequiredService<INoteRepository>().CreateAsync(new Note
            {
                Timestamp = slot.UtcDateTime,
                Text = "sent",
                LegacyId = legacyId,
                DataSource = "careportal",
            }, WriteOrigin.Live);
        }
        await UpstreamAcceptedAsync(legacyId);
        await using (var scope = OpenTenantScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
            {
                Timestamp = slot.UtcDateTime,
                Insulin = 1,
                LegacyId = legacyId,
                DataSource = "careportal",
            }, WriteOrigin.Live);
        }
        var upstream = Upstream(slot);
        Hold(upstream, legacyId, slot);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(1);
        Identifiers(upstream).Should().Equal(AnotherClient);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Notes.AnyAsync(n => n.LegacyId == legacyId)).Should().BeFalse();
    }

    /// <summary>An edit upstream accepted made the pulled document one Nocturne wrote.</summary>
    [Fact]
    public async Task AMealWhoseCarbsTheNightscoutConnectorPulled_DeletedByItsId_LosesTheCarbsCopyUpstreamAcceptedAnEditOf()
    {
        var slot = UniqueSlot();
        var (bolusId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var meal = await StoreMealAsync(slot, bolusId, carbsId, carbsSource: DataSources.NightscoutConnector);
        await UpstreamAcceptedAsync(carbsId);
        var upstream = Upstream(slot);
        Hold(upstream, bolusId, slot);
        Hold(upstream, carbsId, slot.AddMinutes(1));

        (await DeleteAsACallerAsync(upstream, MongoObjectId.FromGuid(meal))).Should().BeTrue();

        Identifiers(upstream).Should().BeEquivalentTo([bolusId, AnotherClient]);
    }

    /// <summary>The delete takes the span and the record beside it, so nothing here stands for the copy any more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordASpanHoldsTheIdOf_DeletedByThatId_RemovesTheCopyUpstreamAccepted(bool accepted)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Temporary Override",
            Duration = 60,
            Reason = "Exercise",
            CreatedAt = At(slot),
        }, writeBackEnabled: false);
        await using (var scope = OpenTenantScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
            {
                Timestamp = slot.UtcDateTime,
                Insulin = 1,
                LegacyId = legacyId,
                DataSource = "careportal",
            }, WriteOrigin.Live);
        }
        if (accepted)
            await UpstreamAcceptedAsync(legacyId);
        Hold(upstream, legacyId, slot);

        (await DeleteAsync(upstream, legacyId)).Should().BeTrue();

        Deletes(upstream).Should().Be(accepted ? 1 : 0);
        Identifiers(upstream).Should().BeEquivalentTo(accepted ? [AnotherClient] : [legacyId, AnotherClient]);
    }

    [Fact]
    public async Task AnUploadBesideAnotherSourcesCopy_TakenBackByItsApp_KeepsItsCopyForThatOne()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var pumpId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, Bolus(legacyId, slot));
        await CreateAsync(upstream, new Treatment
        {
            Id = pumpId,
            EventType = "Correction Bolus",
            Insulin = 0.7,
            CreatedAt = At(slot.AddSeconds(5)),
            DataSource = DataSources.MyLifeConnector,
        }, writeBackEnabled: false);

        (await WithWriteBackAsync(upstream, s => s.TakeBackTreatmentAsync(legacyId))).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().Contain([AnotherClient, legacyId]);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.Where(b => b.LegacyId == pumpId || b.LegacyId == legacyId).Select(b => b.LegacyId).ToListAsync()).Should().Equal(pumpId);
    }

    /// <summary>
    /// Other carbs of the meal are the ones served with its bolus, so its own are served apart, while upstream holds them
    /// and the bolus as one document.
    /// </summary>
    [Fact]
    public async Task CarbsServedApartFromTheirBolus_TakenBackByTheirApp_LeaveItsDocumentUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = Upstream(slot);
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Meal Bolus",
            Insulin = 0.7,
            Carbs = 20,
            CreatedAt = At(slot),
            DataSource = "careportal",
        });
        await UpstreamAcceptedAsync(legacyId);
        var own = await WithWriteBackAsync(upstream, async (ITreatmentService _, IServiceProvider services) =>
        {
            var carbs = services.GetRequiredService<ICarbIntakeRepository>();
            var sent = (await carbs.GetByLegacyIdAsync(legacyId))!;
            await carbs.CreateAsync(new CarbIntake
            {
                Timestamp = sent.Timestamp,
                CorrelationId = sent.CorrelationId,
                Carbs = 50,
                DataSource = "careportal",
                LegacyId = MongoObjectId.NewObjectId(),
            }, WriteOrigin.Live);
            return sent.Id;
        });
        await CreateAsync(upstream, new Treatment
        {
            Id = MongoObjectId.NewObjectId(),
            EventType = "Carb Correction",
            Carbs = 20,
            CreatedAt = At(slot.AddSeconds(5)),
            DataSource = DataSources.MyLifeConnector,
        }, writeBackEnabled: false);

        (await WithWriteBackAsync(upstream, s => s.TakeBackTreatmentAsync(MongoObjectId.FromGuid(own)))).Should().BeTrue();

        Deletes(upstream).Should().Be(0);
        Identifiers(upstream).Should().Contain(legacyId);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.CarbIntakes.AnyAsync(c => c.Id == own)).Should().BeFalse();
        (await db.Boluses.CountAsync(b => b.LegacyId == legacyId)).Should().Be(1);
    }

    /// <summary>
    /// Runs <paramref name="act"/>, what another request does, once: when the first write reaches
    /// <paramref name="upstream"/>, before it is stored there or, with <paramref name="onceUpstreamHoldsIt"/>, after it
    /// and before the answer.
    /// </summary>
    private sealed class DuringTheFirstWrite(HttpMessageHandler upstream, bool onceUpstreamHoldsIt, Func<Task> act) : DelegatingHandler(upstream)
    {
        private bool _done;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var first = !_done && request.Method != HttpMethod.Get;
            _done |= first;
            if (first && !onceUpstreamHoldsIt)
                await act();
            var response = await base.SendAsync(request, cancellationToken);
            if (first && onceUpstreamHoldsIt)
                await act();
            return response;
        }
    }

    /// <summary>Answers every find from <paramref name="upstream"/> and refuses every write.</summary>
    private sealed class RefusingWrites(HttpMessageHandler upstream) : DelegatingHandler(upstream)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Get
                ? base.SendAsync(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("refused") });
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("refused") });
    }
}
