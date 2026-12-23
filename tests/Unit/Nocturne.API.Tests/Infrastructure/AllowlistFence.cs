using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// What a guard pins: the members allowed to do one thing, each with the reason it may, and how a
/// source is searched, through the semantic model, for the members that do it.
/// </summary>
/// <param name="rule">What the members do, said when an unlisted one is found.</param>
/// <param name="allowed">The members that may, each written <c>path: Type.Member</c>.</param>
/// <param name="find">Finds the members of a source that do it.</param>
internal sealed class AllowlistFence(
    string rule,
    IEnumerable<string> allowed,
    Func<CSharpCompilation, SourceFile, MemberUses> find)
{
    private readonly IReadOnlyCollection<string> _allowed = [.. allowed];

    private readonly Lazy<MemberUses> _inSrc = new(() => RepoCompilation.ScanSrc(find));

    /// <inheritdoc cref="AllowlistFence"/>
    /// <param name="allowed">The members that may, each written <c>path: Type.Member</c>, with why.</param>
    public AllowlistFence(string rule, IReadOnlyDictionary<string, string> allowed, Func<CSharpCompilation, SourceFile, MemberUses> find)
        : this(rule, allowed.Keys, find)
    {
    }

    /// <summary>Finds the members that use a symbol <paramref name="matches"/> accepts, written as one of <paramref name="names"/>.</summary>
    public static Func<CSharpCompilation, SourceFile, MemberUses> Using(IReadOnlyCollection<string> names, Func<ISymbol, bool> matches) =>
        (compilation, source) => compilation.MembersUsing(source, names, matches);

    /// <summary>Finds the members that use the member <paramref name="name"/> of <paramref name="type"/>, or of a type that implements it.</summary>
    public static Func<CSharpCompilation, SourceFile, MemberUses> Using(Type type, string name) =>
        Using([name], symbol => symbol.IsMemberOrImplementation(type, name));

    /// <summary>Finds the members that name one of <paramref name="types"/>.</summary>
    public static Func<CSharpCompilation, SourceFile, MemberUses> Naming(params Type[] types) =>
        (compilation, source) => compilation.MembersNaming(source, types);

    public string Rule { get; } = rule;

    public void ShouldAdmitOnlyTheListed(string because = "allowlist a new member here deliberately")
    {
        _inSrc.Value.Unbound.Should().BeEmpty($"a name the scan cannot bind may be one it fences: {Rule}");
        _inSrc.Value.Members.Except(_allowed).Should().BeEmpty($"{Rule}; {because}");
    }

    /// <summary>An entry that no longer matches a member would silently cover a future one.</summary>
    public void ShouldHaveNoStaleEntry() =>
        _allowed.Except(_inSrc.Value.Members).Should().BeEmpty("a stale entry would silently cover a future use in that member");

    /// <summary>
    /// What the fence finds in one inline source, compiled against the API and everything it references
    /// beside a <paramref name="support"/> file that holds the usings and declarations it shares with others.
    /// </summary>
    public MemberUses FoundIn(SourceFile source, string support = "") =>
        find(RepoCompilation.BesideTheApi(source, support), source);

    /// <summary>Members of an inline source that do it and are not allowed to.</summary>
    public IReadOnlyList<string> Unlisted(SourceFile source, string support = "") =>
        [.. Bound(source, support).Except(_allowed)];

    /// <summary>Entries an inline source does not match.</summary>
    public IReadOnlyList<string> Stale(SourceFile source, string support = "") =>
        [.. _allowed.Except(Bound(source, support))];

    private List<string> Bound(SourceFile source, string support)
    {
        var found = FoundIn(source, support);
        found.Unbound.Should().BeEmpty("a snippet that does not bind pins nothing");
        return found.Members;
    }
}
