using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// The held legacy ids a decomposer reads before it writes hold the live rows a history-clamped writer
/// cannot see, as the write's own recreation check does.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ClampedHeldLegacyIdsTests(RlsCompletenessFixture fx) : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task RepositoryHeldIds_HoldANoteStoredBeforeTheWindow()
    {
        await SeedHiddenNoteAsync("note-repo");
        await using var scope = ClampedScope();
        var notes = new NoteRepository(
            Factory(scope), Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<NoteRepository>.Instance);

        (await notes.GetByLegacyIdsAsync(["note-repo"])).Should().BeEmpty("the clamp hides the note");
        var held = await notes.GetHeldLegacyIdsAsync(["note-repo"]);
        held.Held.Should().Equal("note-repo");
        held.DeletedByUser.Should().BeEmpty();
    }

    [Fact]
    public async Task TreatmentKeysHeldIds_HoldANoteStoredBeforeTheWindow()
    {
        await SeedHiddenNoteAsync("note-keys");
        await using var scope = ClampedScope();

        var held = await new DecomposedTreatmentKeys(Factory(scope), TimeProvider.System)
            .GetHeldLegacyIdsAsync(["note-keys"]);

        held.Held.Should().Equal("note-keys");
        held.DeletedByUser.Should().BeEmpty();
    }

    [Fact]
    public async Task TreatmentKeysHeldClientIds_HoldTheClientIdsOfANoteStoredBeforeTheWindow()
    {
        await SeedHiddenNoteAsync("note-client-ids", """{"NSCLIENT_ID":"client-9"}""");
        await using var scope = ClampedScope();

        var held = await new DecomposedTreatmentKeys(Factory(scope), TimeProvider.System)
            .GetHeldClientIdsAsync(["note-client-ids"]);

        var row = held.Should().ContainSingle().Subject;
        row.LegacyId.Should().Be("note-client-ids");
        row.Live.Should().BeTrue();
        row.ClientIds.Should().Equal(null, "client-9", null);
    }

    [Fact]
    public async Task SpanHeldIds_HoldATemporaryTargetThatEndedBeforeTheWindow()
    {
        var now = DateTime.UtcNow;
        await using (var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant))
        {
            owner.StateSpans.Add(new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "TemporaryTarget",
                State = "stored",
                LegacyId = "span-keys",
                StartTimestamp = now.AddDays(-4),
                EndTimestamp = now.AddDays(-3),
            });
            await owner.SaveChangesAsync();
        }
        await using var scope = ClampedScope();

        var held = await new StateSpanLegacyKeys(Factory(scope), DecomposedTreatmentKeys.TreatmentSpanCategories)
            .GetHeldLegacyIdsAsync(["span-keys"], CancellationToken.None);

        held.Held.Should().Equal("span-keys");
        held.DeletedByUser.Should().BeEmpty();
    }

    private async Task SeedHiddenNoteAsync(string legacyId, string? additionalProperties = null)
    {
        await using var owner = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);
        owner.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            LegacyId = legacyId,
            Timestamp = DateTime.UtcNow.AddDays(-3),
            Text = "stored",
            AdditionalPropertiesJson = additionalProperties,
        });
        await owner.SaveChangesAsync();
    }

    private AsyncServiceScope ClampedScope()
    {
        var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        return scope;
    }

    private static INocturneDbContextFactory Factory(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();
}
