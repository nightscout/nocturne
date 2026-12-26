using System.Text.RegularExpressions;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>sensor_glucose.is_secondary_stream</c> holds the outcome of the stream rule over each bucket's
/// visible readings, and <c>GlucoseStreamFlags</c> recomputes it whole buckets at a time under the
/// tenant's stream lock. Any other write could set one reading's flag without the rest of its bucket,
/// so only that module's statement may write it.
/// </summary>
/// <remarks>
/// A write is any assignment of the <c>SensorGlucoseEntity.IsSecondaryStream</c> property, however it
/// is reached (initializer, compound, null-conditional, deconstruction, <c>ref</c> or <c>out</c>), an
/// <c>ExecuteUpdate</c> setter selecting it, or SQL setting <c>is_secondary_stream</c>. Migrations are
/// exempt: they add the column and leave the values to the recompute job.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class SecondaryStreamWriterGuardTests
{
    private const string Flag = nameof(SensorGlucoseEntity.IsSecondaryStream);

    private static readonly AllowlistFence Writers = new(
        "a stream flag written outside GlucoseStreamFlags can leave a bucket showing two streams or none",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.WriteAsync"],
        (compilation, source) => source.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal)
            ? MemberUses.None
            : MemberUses.Of(
            [
                compilation.MembersWriting(source, [Flag], symbol => symbol.IsMember(typeof(SensorGlucoseEntity), Flag)),
                new(
                    [.. SqlLiterals.In(source.Tree).Where(literal => FlagWrite().IsMatch(literal.Text))
                        .Select(literal => $"{source.Path}: {EnclosingMember.Of(literal.Node)}")],
                    []),
            ]));

    private const string Usings = """
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Infrastructure.Data.Entities.V4;
        """;

    [Fact]
    public void OnlyTheStreamModuleWritesTheFlag() => Writers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void TheListedWriterStillWrites() => Writers.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsSecondaryStream = true; }", true)]
    [InlineData("class C { object M() => new SensorGlucoseEntity { IsSecondaryStream = true }; }", true)]
    [InlineData("class C { SensorGlucoseEntity M() => new() { IsSecondaryStream = true }; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsSecondaryStream |= true; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity? g) => g?.IsSecondaryStream = true; }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g, int n) => (g.IsSecondaryStream, n) = (true, 1); }", true)]
    [InlineData("class C { void M(SensorGlucoseEntity g, ref bool flag) { } void N(SensorGlucoseEntity g) => M(g, ref g.IsSecondaryStream); }", true)]
    [InlineData("class C { Task M(IQueryable<SensorGlucoseEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, true)); }", true)]
    [InlineData("class C { Task M(IQueryable<SensorGlucoseEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(e => (e.IsSecondaryStream), true)); }", true)]
    [InlineData("class C { string Sql => \"UPDATE sensor_glucose SET mgdl = 1, is_secondary_stream = true\"; }", true)]
    [InlineData("class C { object M(IQueryable<SensorGlucoseEntity> q) => q.Where(e => !e.IsSecondaryStream); }", false)]
    [InlineData("class C { bool M(SensorGlucoseEntity g) => g.IsSecondaryStream; }", false)]
    [InlineData("class C { string Sql => \"SELECT id FROM sensor_glucose WHERE NOT is_secondary_stream\"; }", false)]
    [InlineData("class C { void M(SensorGlucoseEntity g) => g.IsDuplicate = true; }", false)]
    [InlineData("class Other { public bool IsSecondaryStream; } class C { void M(Other o) => o.IsSecondaryStream = true; }", false)]
    public void RecognisesAWrite(string source, bool write)
    {
        var found = Writers.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Any().Should().Be(write);
    }

    [Fact]
    public void TheGuardReportsAFlagNameItCannotBind() =>
        Writers.FoundIn(new SourceFile("src/X.cs", "class C { void M(Missing g) => g.IsSecondaryStream = true; }"), Usings)
            .Unbound.Should().ContainSingle();

    [GeneratedRegex(@"\bset\b[^;]*\bis_secondary_stream\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex FlagWrite();
}
