using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// What a purge of a source announces of the spans it opened again. It has a database of its own: its spans would
/// change the statistics that the plans of <see cref="SourceOwnedDataRepositoryPostgresTests"/> are chosen by.
/// </summary>
[Trait("Category", "Integration")]
public class SourcePurgeAnnouncementPostgresTests(SourcePurgeAnnouncementPostgresTests.Database database)
    : IClassFixture<SourcePurgeAnnouncementPostgresTests.Database>
{
    private const string Source = "loop-connector";
    private const string OtherSource = "other-connector";

    public sealed class Database() : MigratedDatabase("source_purge_announcement");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    /// <summary>
    /// The source's own first span, which its second one had ended, goes with it. The spans of the other source each
    /// ended at one of the source's.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 1)]
    public async Task APurgeAnnouncesTheNewestSpansOfOtherSourcesItOpenedAgain(int ended)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"purge-{tenant:N}", "source-purge-announcement-test");
        }
        var start = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = Context(tenant))
        {
            var last = new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = nameof(StateSpanCategory.Override),
                State = "Custom",
                Source = Source,
                StartTimestamp = start.AddHours(ended * 2),
            };
            db.StateSpans.Add(last);
            for (var i = 0; i < ended; i++)
            {
                var by = new StateSpanEntity
                {
                    Id = Guid.CreateVersion7(),
                    Category = last.Category,
                    State = "Custom",
                    Source = Source,
                    StartTimestamp = start.AddHours((i * 2) + 1),
                    EndTimestamp = last.StartTimestamp,
                    SupersededById = last.Id,
                };
                db.StateSpans.AddRange(by, new StateSpanEntity
                {
                    Id = Guid.CreateVersion7(),
                    Category = last.Category,
                    State = "Custom",
                    Source = OtherSource,
                    LegacyId = $"other-{i}",
                    StartTimestamp = start.AddHours(i * 2),
                    EndTimestamp = by.StartTimestamp,
                    SupersededById = by.Id,
                });
            }

            await db.SaveChangesAsync();
        }
        var changes = new RecordingRecordChanges();
        var repository = new SourceOwnedDataRepository(new SuppliedContextFactory(() => Context(tenant)), new TestAuditActor { SubjectName = "tester" }, Mock.Of<IStatusOverrideKeeper>(), changes);

        await repository.SoftDeleteAsync(RecordSelector.ForSource(Source), CancellationToken.None);

        changes.Batches.Should().HaveCount(2);
        var change = changes.Batches[1].Changes.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        var announced = change.Updated.Cast<StateSpan>().ToList();
        announced.Should().HaveCount(Math.Min(ended, AuditedBulkDeleteExtensions.BroadcastMaterializationCap))
            .And.OnlyContain(s => s.Source == OtherSource);
        var newest = announced.MaxBy(s => s.StartTimestamp)!;
        (newest.OriginalId, newest.EndTimestamp).Should().Be(($"other-{ended - 1}", null));
        change.Settled.Should().BeEquivalentTo(announced.Select(s => s.RecordId!.Value));
    }
}
