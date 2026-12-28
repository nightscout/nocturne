using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>A stored row deleted after a re-date read it and before the re-date writes its batch.</summary>
[Trait("Category", "Unit")]
public sealed class RedateDeletedRowTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static TempBasal Span(string legacyId, DateTime start) => new()
    {
        LegacyId = legacyId,
        DataSource = Source,
        StartTimestamp = start,
        EndTimestamp = start.AddMinutes(30),
        Rate = 1,
        Origin = TempBasalOrigin.Scheduled,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_row_deleted_in_between_stays_deleted_and_the_others_move(bool byUser)
    {
        (await _store.Publisher.PublishTempBasalsAsync(
            [Span("kept", Noon), Span("deleted", Noon.AddHours(1))], Source, WriteOrigin.Live)).Should().BeTrue();
        _store.WhileSettling = () => _store.Context.TempBasals.Where(row => row.LegacyId == "deleted")
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.DeletedAt, Noon.AddDays(1))
                .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), byUser));

        var redated = await _store.Publisher.RedateTempBasalsAsync(
            [Span("kept", Noon.AddHours(-5)), Span("deleted", Noon.AddHours(-4))], Source);

        redated.Should().BeTrue();
        var rows = await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        rows.Select(row => (row.LegacyId, row.Timestamp, Deleted: row.DeletedAt != null)).Should().BeEquivalentTo(
            new[] { ("kept", Noon.AddHours(-5), false), ("deleted", Noon.AddHours(1), true) });
    }
}
