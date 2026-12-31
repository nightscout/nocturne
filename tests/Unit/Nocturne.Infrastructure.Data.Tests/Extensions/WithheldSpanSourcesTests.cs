using System.Linq.Expressions;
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
    [Fact]
    public void AClampedReader_IsGivenEveryColumnOfASpan_ButTheSourceAndWriterOfAReopenedOne() =>
        WithholdsOnlyFromReopened(WithheldSpanSources.WithSourceWithheld, nameof(StateSpanEntity.Source), nameof(StateSpanEntity.WriterGrantId));

    [Fact]
    public void AClampedReader_IsGivenEveryColumnOfAnActivation_ButTheSourceAndWriterOfAReopenedOne() =>
        WithholdsOnlyFromReopened(
            WithheldSpanSources.ActivationWithSourceWithheld,
            nameof(ProfileActivationEntity.DataSource), nameof(ProfileActivationEntity.WriterGrantId));

    private static void WithholdsOnlyFromReopened<T>(Expression<Func<T, T>> projection, params string[] withheld)
        where T : class, new()
    {
        PropertyInfo[] columns = [.. typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite)];
        var reopened = Filled<T>(columns, reopened: true);
        var plain = Filled<T>(columns, reopened: false);
        var known = new[] { reopened, plain }.AsQueryable().Select(projection).ToList();

        foreach (var column in columns)
        {
            column.GetValue(known[0]).Should().Be(withheld.Contains(column.Name) ? null : column.GetValue(reopened), column.Name);
            column.GetValue(known[1]).Should().Be(column.GetValue(plain), column.Name);
        }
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

    private static T Filled<T>(PropertyInfo[] columns, bool reopened)
        where T : new()
    {
        var row = new T();
        foreach (var column in columns)
        {
            var type = Nullable.GetUnderlyingType(column.PropertyType) ?? column.PropertyType;
            column.SetValue(row, column.Name == nameof(StateSpanEntity.ReopenedIntoWindow) ? reopened
                : type == typeof(string) ? column.Name
                : type == typeof(Guid) ? Guid.NewGuid()
                : type == typeof(DateTime) ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(column.Name.Length)
                : type == typeof(bool) ? true
                : type == typeof(string[]) ? new[] { column.Name }
                : type == typeof(int) || type == typeof(long) || type == typeof(double) ? Convert.ChangeType(column.Name.Length, type)
                : type.IsEnum ? Enum.GetValues(type).GetValue(1)
                : throw new NotSupportedException($"{column.Name} is a {type.Name}; give it a value here"));
        }

        return row;
    }
}
