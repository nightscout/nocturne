using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// <see cref="SourceFilter.Parts{TEntity}"/> evaluated in memory: each row <see cref="SourceFilter.For{TEntity}"/>
/// holds is in exactly one part, and no other row is in any.
/// </summary>
[Trait("Category", "Unit")]
public class SourceFilterTests
{
    private const string Source = "loop-connector";

    public static TheoryData<string?, string?> Handles() => new()
    {
        { Source, Source },
        { Source, null },
        { Source, "phone" },
        { null, Source },
        { "aaa-connector", Source },
        { "zzz-connector", Source },
        { null, null },
        { "aaa-connector", "phone" },
        { null, "phone" },
    };

    [Theory]
    [MemberData(nameof(Handles))]
    public void ARowIsInOnePartExactlyWhenEitherHandleNamesTheSource(string? dataSource, string? device)
    {
        var row = new BolusEntity { DataSource = dataSource, Device = device };

        var parts = SourceFilter.Parts<BolusEntity>(Source).Count(part => part.Compile()(row));

        parts.Should().Be(SourceFilter.For<BolusEntity>(Source).Compile()(row) ? 1 : 0);
    }

    private static readonly string LongSource = "loop://".PadRight(300, 'x');

    [Fact]
    public void ALongSourceNamesTheRowsThatHoldItsDeviceCut()
    {
        Named(new BolusEntity { Device = LongSource[..256] }).Should().BeTrue();
        Named(new HeartRateEntity { Device = LongSource[..255] }).Should().BeTrue("a health table holds one character less");
        Named(new BolusEntity { Device = LongSource[..255] }).Should().BeFalse("that is another device");
    }

    [Fact]
    public void ALongSourceIsComparedWholeWithADataSource()
    {
        Named(new BolusEntity { DataSource = LongSource[..256] }).Should().BeFalse("a data source is an identity");
    }

    /// <summary>Whether <see cref="LongSource"/> names <paramref name="row"/>, by both forms of the filter.</summary>
    private static bool Named<TEntity>(TEntity row)
        where TEntity : ISourcedEntity
    {
        var named = SourceFilter.For<TEntity>(LongSource).Compile()(row);
        SourceFilter.Parts<TEntity>(LongSource).Count(part => part.Compile()(row)).Should().Be(named ? 1 : 0);
        return named;
    }
}
