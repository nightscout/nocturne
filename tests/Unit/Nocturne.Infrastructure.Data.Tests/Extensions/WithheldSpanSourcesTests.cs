using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

[Trait("Category", "Unit")]
public class WithheldSpanSourcesTests
{
    /// <summary>The projection names every column, so a new one a read needs would be lost for a clamped reader.</summary>
    [Fact]
    public void AClampedReader_IsGivenEveryColumnOfASpan_ButTheSourceAndWriterOfAReopenedOne()
    {
        PropertyInfo[] columns = [.. typeof(StateSpanEntity).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite)];
        var reopened = Filled(columns, reopened: true);
        var plain = Filled(columns, reopened: false);
        var known = new[] { reopened, plain }.AsQueryable().Select(WithheldSpanSources.WithSourceWithheld).ToList();

        foreach (var column in columns)
        {
            object? withheld = column.Name is nameof(StateSpanEntity.Source) or nameof(StateSpanEntity.WriterGrantId) ? null : column.GetValue(reopened);
            column.GetValue(known[0]).Should().Be(withheld, column.Name);
            column.GetValue(known[1]).Should().Be(column.GetValue(plain), column.Name);
        }
    }

    [Fact]
    public void AClampedReader_IsGivenEveryColumnOfAnActivation_ButTheSourceAndWriterOfAReopenedOne()
    {
        var reopened = new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(), BaseProfileName = "Night", Phase = "Requested", Origin = "Uploader", EnteredBy = "person",
            DataSource = "source", WriterGrantId = Guid.CreateVersion7(), ReopenedIntoWindow = true, Percentage = 90,
        };
        var plain = new ProfileActivationEntity { DataSource = "source", WriterGrantId = Guid.CreateVersion7(), BaseProfileName = "Day" };

        var known = new[] { reopened, plain }.AsQueryable().Select(WithheldSpanSources.ActivationWithSourceWithheld).ToList();

        known[0].Should().BeEquivalentTo(reopened, o => o.Excluding(a => a.DataSource).Excluding(a => a.WriterGrantId));
        (known[0].DataSource, known[0].WriterGrantId).Should().Be((null, null));
        known[1].Should().BeEquivalentTo(plain);
    }

    [Theory]
    [InlineData(true, 26, 23, true)]
    [InlineData(true, 23, 26, false)]
    [InlineData(true, null, 26, false)]
    [InlineData(false, 26, 26, false)]
    public void OnlyASpanAClampedWriteOpensFromAStoredRecordBeforeTheWindow_IsMarked(
        bool clamped, int? recordHoursAgo, int startHoursAgo, bool marked)
    {
        var reader = new CategoryReadContext();
        if (clamped)
            reader.ClampMemberHistory();
        using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().Options);
        db.ReadContext = new TenantReadContext(null, reader, null);
        var span = new StateSpan
        {
            StartTimestamp = DateTime.UtcNow.AddHours(-startHoursAgo),
            OpenedFromRecordAt = recordHoursAgo is { } hours ? DateTime.UtcNow.AddHours(-hours) : null,
        };

        WithheldSpanSources.OpenedFromHidden(db, span).Should().Be(marked);
    }

    private static StateSpanEntity Filled(PropertyInfo[] columns, bool reopened)
    {
        var span = new StateSpanEntity();
        foreach (var column in columns)
        {
            var type = Nullable.GetUnderlyingType(column.PropertyType) ?? column.PropertyType;
            column.SetValue(span, type == typeof(string) ? column.Name
                : type == typeof(Guid) ? Guid.NewGuid()
                : type == typeof(DateTime) ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(column.Name.Length)
                : type == typeof(bool) ? true
                : type == typeof(string[]) ? new[] { column.Name }
                : throw new NotSupportedException($"{column.Name} is a {type.Name}; give it a value here"));
        }

        span.ReopenedIntoWindow = reopened;
        return span;
    }
}
