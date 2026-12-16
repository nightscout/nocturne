using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Core.Contracts.Events;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A V4 write reaches its subscribers only through <see cref="IRecordChangePublisher"/>: no per-type
/// broadcaster port survives under <c>src</c>, and in Infrastructure only the publisher knows the
/// subscribers, so no repository can call one past the stage order.
/// </summary>
/// <remarks>
/// The subscribers are the names the model binds to <see cref="IRecordChangeSubscriber"/>, however the
/// type is spelt or aliased. The removed port binds to nothing, so it is found by its name: a type
/// declared with it, or an identifier of it in code. A comment that mentions it is not one.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RecordChangeSeamGuardTests
{
    private const string Publisher = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/RecordChangePublisher.cs";

    private const string RemovedPort = "IV4RecordBroadcaster";

    private static readonly string Subscriber = typeof(IRecordChangeSubscriber).FullName!;

    [Fact]
    public void No_source_names_the_per_type_broadcaster_port()
    {
        RepoSources.Src
            .Where(file => Mentions(file.Text))
            .Select(file => file.Path)
            .Should().BeEmpty("a V4 write announces through IRecordChangePublisher");
    }

    [Fact]
    public void Only_the_publisher_references_the_subscribers_in_infrastructure()
    {
        var compilation = RepoCompilation.Under("src");
        var sources = RepoSources.Under("src/Infrastructure/Nocturne.Infrastructure.Data").ToList();
        var reached = sources.Select(file => (file, Reached: compilation.Naming(file, [Subscriber]))).ToList();

        reached.SelectMany(r => r.Reached.UnboundMembers(r.file)).Should().BeEmpty("a name the scan cannot bind proves nothing about what it references");

        reached.Where(r => r.Reached.Nodes.Count > 0).Select(r => r.file.Path)
            .Should().Equal([Publisher], "subscribers run only in the publisher's stage order");
    }

    [Theory]
    [InlineData("interface IV4RecordBroadcaster { }", true)]
    [InlineData("class C { IV4RecordBroadcaster? port; }", true)]
    [InlineData("// IV4RecordBroadcaster was removed\nclass C { }", true)]
    [InlineData("/// <see cref=\"IV4RecordBroadcaster\"/>\nclass C { }", true)]
    [InlineData("class C { }", false)]
    public void The_guard_sees_the_removed_port_anywhere_in_a_source(string source, bool mentioned)
    {
        Mentions(source).Should().Be(mentioned);
    }

    [Theory]
    [InlineData("class C { IRecordChangeSubscriber? s; }", 1)]
    [InlineData("class C { Nocturne.Core.Contracts.Events.IRecordChangeSubscriber? s; }", 1)]
    [InlineData("using Subscriber = Nocturne.Core.Contracts.Events.IRecordChangeSubscriber;\nclass C { Subscriber? s; }", 2)]
    [InlineData("class C { IEnumerable<IRecordChangeSubscriber>? all; }", 1)]
    [InlineData("class C : IRecordChangeSubscriber { public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct) => Task.CompletedTask; }", 1)]
    [InlineData("class C { Other? s; }\nclass Other { }", 0)]
    [InlineData("class C { Aliased? s; }", 1)]
    public void The_guard_sees_the_subscribers_however_the_type_is_spelt(string source, int expected)
    {
        var compilation = RepoCompilation.OfSnippet("using Nocturne.Core.Contracts.Events;\n" + source, "global using Aliased = Nocturne.Core.Contracts.Events.IRecordChangeSubscriber;");
        var reached = compilation.Naming(SourceFile.Of(RepoCompilation.SnippetTree(compilation)), [Subscriber]);

        reached.Unbound.Should().BeEmpty();
        reached.Nodes.Should().HaveCount(expected);
    }

    private static bool Mentions(string text) => text.Contains(RemovedPort, StringComparison.Ordinal);
}
