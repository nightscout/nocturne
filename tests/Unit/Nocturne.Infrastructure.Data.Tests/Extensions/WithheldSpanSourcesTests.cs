using System.Reflection;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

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
                : throw new NotSupportedException($"{column.Name} is a {type.Name}; give it a value here"));
        }

        span.ReopenedIntoWindow = reopened;
        return span;
    }
}
