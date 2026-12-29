using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Outside Infrastructure every <c>NocturneDbContext</c> is opened from
/// <see cref="INocturneDbContextFactory"/> in the method that uses it, or handed to it by a caller
/// that opened one; none is injected, resolved from a scope, constructed or registered, and the raw
/// EF factory is not used. No Infrastructure repository uses the raw factory either.
/// <see cref="ICategoryReadContext.IsHistoryClamped"/> is read only where a caller's history ceiling
/// is decided or carried, never to gate a cache.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class PerOperationContextGuardTests
{
    private const string Clamp = nameof(ICategoryReadContext.IsHistoryClamped);

    private static readonly string[] Resolvers =
        ["GetService", "GetRequiredService", "GetKeyedService", "GetRequiredKeyedService", "GetServices"];

    /// <summary>
    /// Where the caller's history ceiling is decided, reported, minted into a credential, carried
    /// into a background scope, set on the connection, or turned into the reader's cache partition
    /// (<c>ReaderCachePartition</c>, which every <c>ITenantCache</c> keys by). An entry names the
    /// file and the member the read sits in, so a new read in a listed file is not covered by its
    /// neighbour.
    /// </summary>
    private static readonly string[] ClampReaders =
    [
        "src/API/Nocturne.API/Controllers/V4/Identity/MyPermissionsController.cs: MyPermissionsController.BuildAsync",
        "src/API/Nocturne.API/Extensions/HttpContextExtensions.cs: HttpContextExtensions.IsCallerHistoryClamped",
        "src/API/Nocturne.API/Services/Identity/AuthorizationService.cs: AuthorizationService.CreateSubjectAsync",
        // A clamped writer cannot give a device its older records, so the device stays listed for the job, which can.
        "src/API/Nocturne.API/Services/Devices/PatientDeviceHistory.cs: PatientDeviceHistory.IsToBeDoneAgain",
        // Only a clamped caller can have sent a meal the clamp hides from them, so only theirs is looked up again.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.ReplaceHiddenSameEventAsync",
        // What the clamp hides of a treatment another write overlapped goes into the document upstream holds, and never into
        // the answer.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.ReadingForUpstreamAsync",
        // What a night the clamp hides keeps goes to clients who are not clamped and upstream, and never into the answer.
        "src/API/Nocturne.API/Services/Realtime/ServedDocuments.cs: ServedDocuments.AsStoredAsync",
        // A clamped caller is not answered the client ids that a re-sent treatment keeps from a row the clamp may hide.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.CreateAsync",
        // The events of a clamped caller's delete or restore go to clients who are not clamped, so what those hold is read past the clamp.
        "src/API/Nocturne.API/Services/Treatments/ServedRowChanges.cs: ServedRowChanges.ReadAsync",
        // Where the visible history starts, so that no value is calculated without doses the clamp hides.
        "src/Core/Nocturne.Core.Contracts/Multitenancy/ICategoryReadContext.cs: CategoryReadContextExtensions.HistoryVisibleFrom",
        // A write reaches a profile switch the clamp hides, so a clamped caller's is looked for past it.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.ReachesAProfileSwitchAsync",
        // The activations a clamped caller's change had ended are settled again as no one, since the clamp hides some of them.
        "src/API/Nocturne.API/Services/ProfileActivations/ProfileActivationWriter.cs: ProfileActivationWriter.WriteBatchAsync",
        "src/API/Nocturne.API/Services/ProfileActivations/ProfileActivationWriter.cs: ProfileActivationWriter.SettleAsNoOneAsync",
        // An activation keeps its source in memory, so whether to serve it is decided for the reader.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/ProfileActivationRepository.cs: ProfileActivationRepository.ToDomain",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/ReaderCachePartition.cs: ReaderCachePartition.Current",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantReadContext.cs: TenantReadContext.HistoryClamped",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantReader.cs: TenantReader.Of",
        // Whether a scope has been narrowed yet, before a reader is carried into it.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantReader.cs: TenantReader.ReadsAsNoOne",
    ];

    private static readonly AllowlistFence ConstructorContexts = Nowhere(
        "open a context per operation from INocturneDbContextFactory", OutsideInfrastructure, TakesContextInConstructor);

    private static readonly AllowlistFence ScopeResolvedContexts = Nowhere(
        "no context is registered in DI; open one from INocturneDbContextFactory", OutsideInfrastructure, ResolvesContext);

    private static readonly AllowlistFence OwnContexts = Nowhere(
        "Infrastructure owns the context's options and lifetime; open one from INocturneDbContextFactory",
        OutsideInfrastructure,
        CreatesOrRegistersContext);

    private static readonly AllowlistFence RawFactories = Nowhere(
        "the raw factory's contexts read no scope; a repository reads as its scope's reader, or pins a tenant, through INocturneDbContextFactory",
        path => OutsideInfrastructure(path) || path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/", StringComparison.Ordinal),
        UsesRawFactory);

    private static readonly AllowlistFence ClampReads = new(
        $"{Clamp} is read where a caller's ceiling is decided or carried; a cache partitions through ITenantCache",
        ClampReaders,
        AllowlistFence.Using(typeof(ICategoryReadContext), Clamp));

    [Fact]
    public void NoTypeOutsideInfrastructureTakesAContextInItsConstructor() => ConstructorContexts.ShouldAdmitOnlyTheListed();

    [Fact]
    public void NothingOutsideInfrastructureResolvesAContextFromAScope() => ScopeResolvedContexts.ShouldAdmitOnlyTheListed();

    [Fact]
    public void NothingOutsideInfrastructureConstructsOrRegistersAContext() => OwnContexts.ShouldAdmitOnlyTheListed();

    [Fact]
    public void NothingOutsideInfrastructureAndNoRepositoryUsesTheRawContextFactory() => RawFactories.ShouldAdmitOnlyTheListed();

    [Fact]
    public void OnlyTheAuthorizationSitesReadTheHistoryClamp()
    {
        ClampReads.ShouldAdmitOnlyTheListed();
        ClampReads.ShouldHaveNoStaleEntry();
    }

    private const string Usings = """
        global using Microsoft.AspNetCore.Mvc;
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Core.Contracts.Multitenancy;
        global using Nocturne.Core.Models.Authorization;
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Services;
        public class OtherContext(DbContextOptions<OtherContext> options) : DbContext(options);
        """;

    [Theory]
    [InlineData("class C { C(NocturneDbContext db) { } }", true)]
    [InlineData("class C { public C(Nocturne.Infrastructure.Data.NocturneDbContext? db) { } }", true)]
    [InlineData("class C(NocturneDbContext db) { NocturneDbContext Db => db; }", true)]
    [InlineData("record C(NocturneDbContext Db);", true)]
    [InlineData("using Db = Nocturne.Infrastructure.Data.NocturneDbContext;\nclass C { C(Db db) { } }", true)]
    [InlineData("class C { C(INocturneDbContextFactory f) { } Task? M(NocturneDbContext db) => null; }", false)]
    [InlineData("class NocturneDbContext2; class C { C(NocturneDbContext2 db) { } }", false)]
    public void DetectsAConstructorContext(string source, bool expected) => Detects(ConstructorContexts, source, expected);

    [Theory]
    [InlineData("class C { object M(IServiceProvider sp) => sp.GetRequiredService<NocturneDbContext>(); }", true)]
    [InlineData("class C { Func<NocturneDbContext> M(IServiceProvider sp) => sp.GetRequiredService<NocturneDbContext>; }", true)]
    [InlineData("class C { object? M(IServiceProvider sp) => sp.GetService<Nocturne.Infrastructure.Data.NocturneDbContext>(); }", true)]
    [InlineData("using Db = Nocturne.Infrastructure.Data.NocturneDbContext;\nclass C { object M(IServiceProvider sp) => sp.GetRequiredService<Db>(); }", true)]
    [InlineData("class C { NocturneDbContext M(IServiceProvider sp) => Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<NocturneDbContext>(sp); }", true)]
    [InlineData("class C { object? M(IServiceProvider sp) => sp.GetService(typeof(NocturneDbContext)); }", true)]
    [InlineData("class C { object M(IServiceProvider sp) => sp.GetRequiredService(typeof(Nocturne.Infrastructure.Data.NocturneDbContext)); }", true)]
    [InlineData("class C { object? M(IServiceProvider sp) => sp.GetService(typeof(INocturneDbContextFactory)); }", false)]
    [InlineData("class C { object? Get([FromServices] NocturneDbContext db) => null; }", true)]
    [InlineData("using Injected = Microsoft.AspNetCore.Mvc.FromServicesAttribute;\nclass C { object? Get([Injected] NocturneDbContext db) => null; }", true)]
    [InlineData("class C { object? Get([FromKeyedServices(\"k\")] NocturneDbContext db) => null; }", true)]
    [InlineData("class C { void M(WebApplication app) => app.MapGet(\"/x\", (NocturneDbContext db) => 1); }", true)]
    [InlineData("class C { void M(WebApplication app) => app.MapPost(\"/x\", async (int id, NocturneDbContext? db) => 1); }", true)]
    [InlineData("class C { static int Handle(NocturneDbContext db) => 1; void M(WebApplication app) => app.MapGet(\"/x\", Handle); }", true)]
    [InlineData("class C { Task? M(NocturneDbContext db) => null; }", false)]
    [InlineData("class C { void M(WebApplication app) => app.MapGet(\"/x\", (INocturneDbContextFactory f) => 1); }", false)]
    [InlineData("class C { void Run(Func<NocturneDbContext, int> f) { } void M() => Run((NocturneDbContext db) => 1); }", false)]
    [InlineData("class C { object M(IServiceProvider sp) => sp.GetRequiredService<INocturneDbContextFactory>(); }", false)]
    public void DetectsAScopeResolvedContext(string source, bool expected) => Detects(ScopeResolvedContexts, source, expected);

    [Theory]
    [InlineData("class C { object M(DbContextOptions<NocturneDbContext> o) => new NocturneDbContext(o); }", true)]
    [InlineData("class C { NocturneDbContext M(DbContextOptions<NocturneDbContext> o) => new(o); }", true)]
    [InlineData("class C { object M(DbContextOptions<NocturneDbContext> o) => new Nocturne.Infrastructure.Data.NocturneDbContext(o); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddDbContext<NocturneDbContext>(); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddDbContextPool<NocturneDbContext>(o => { }); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddPooledDbContextFactory<NocturneDbContext>(o => { }); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddDbContextFactory<NocturneDbContext>(o => { }); }", true)]
    [InlineData("class C { void M(IHostApplicationBuilder b) => b.AddNpgsqlDbContext<NocturneDbContext>(\"db\"); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddScoped<NocturneDbContext>(); }", true)]
    [InlineData("class C { void M(IServiceCollection s, NocturneDbContext db) => s.AddSingleton(db); }", true)]
    [InlineData("class C { void M(IServiceCollection s) => s.AddDbContext<OtherContext>(); }", false)]
    [InlineData("class C { object M(DbContextOptions<OtherContext> o) => new OtherContext(o); }", false)]
    public void DetectsAConstructedOrRegisteredContext(string source, bool expected) => Detects(OwnContexts, source, expected);

    [Theory]
    [InlineData("class C { C(IDbContextFactory<NocturneDbContext> f) { } }", true)]
    [InlineData("class C { object M(IServiceProvider sp) => sp.GetRequiredService<IDbContextFactory<NocturneDbContext>>(); }", true)]
    [InlineData("using Raw = Microsoft.EntityFrameworkCore.IDbContextFactory<Nocturne.Infrastructure.Data.NocturneDbContext>;\nclass C { C(Raw f) { } }", true)]
    [InlineData("class C { C(IDbContextFactory<OtherContext> f) { } }", false)]
    public void DetectsTheRawFactory(string source, bool expected) => Detects(RawFactories, source, expected);

    [Theory]
    [InlineData("class C { bool M(ICategoryReadContext c) => c.IsHistoryClamped; }", true)]
    [InlineData("class C { bool M(ICategoryReadContext? c) => c?.IsHistoryClamped == true; }", true)]
    [InlineData("class C { bool M(ICategoryReadContext c) => c is { IsHistoryClamped: true }; }", true)]
    [InlineData("class C { bool M(CategoryReadContext c) => c.IsHistoryClamped; }", true)]
    [InlineData("class C { bool M() => MemberScopeResolver.IsHistoryClamped(false, false, []); }", false)]
    [InlineData("interface I { bool IsHistoryClamped { get; } }", false)]
    [InlineData("/// <see cref=\"ICategoryReadContext.IsHistoryClamped\"/>\nclass C { }", false)]
    public void DetectsAClampRead(string source, bool expected) => Detects(ClampReads, source, expected);

    [Fact]
    public void AContextTheScanCannotBindIsReported() =>
        ConstructorContexts.FoundIn(new SourceFile("src/X.cs", "class C { C(NocturneDbContext db) { } }")).Unbound.Should().ContainSingle();

    private static void Detects(AllowlistFence fence, string source, bool expected)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Any().Should().Be(expected);
    }

    private static bool OutsideInfrastructure(string path) => !path.StartsWith("src/Infrastructure/", StringComparison.Ordinal);

    /// <summary>A fence no member is listed in, around the nodes <paramref name="does"/> accepts in the files <paramref name="covers"/>.</summary>
    private static AllowlistFence Nowhere(string rule, Func<string, bool> covers, Func<SemanticModel, SyntaxNode, bool> does) => new(
        rule,
        Array.Empty<string>(),
        (compilation, source) =>
        {
            if (!covers(source.Path) || source.Path.Contains("/Migrations/", StringComparison.Ordinal))
                return MemberUses.None;

            var model = compilation.GetSemanticModel(source.Tree);
            return new(
                [.. source.Tree.GetRoot().DescendantNodes().Where(node => does(model, node)).Select(node => $"{source.Path}: {EnclosingMember.Of(node)}").Distinct()],
                [.. source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()
                    .Where(name => name.Identifier.ValueText is Context or RawFactory or nameof(FromServicesAttribute) or "FromServices"
                        or nameof(FromKeyedServicesAttribute) or "FromKeyedServices")
                    .Where(name => model.BoundLoosely(name) is null)
                    .Select(name => $"{source.Path}: {EnclosingMember.Of(name)}")]);
        });

    private const string Context = nameof(NocturneDbContext);

    private const string RawFactory = "IDbContextFactory";

    /// <summary>A type argument that is the context, bound on its own so that it counts whether or not the method does.</summary>
    private static bool TakesContext(SemanticModel model, GenericNameSyntax generic) =>
        generic.TypeArgumentList.Arguments.Any(argument => IsContext(model.GetTypeInfo(argument).Type));

    private static bool Registers(string name) =>
        name.StartsWith("Add", StringComparison.Ordinal) || name.StartsWith("TryAdd", StringComparison.Ordinal);

    private static bool IsContext(ITypeSymbol? type) => type.Is(typeof(NocturneDbContext));

    private static bool IsContext(SemanticModel model, ParameterSyntax parameter) =>
        parameter.Type is { } type && IsContext(model.GetTypeInfo(type).Type);

    private static bool TakesContextInConstructor(SemanticModel model, SyntaxNode node) => node switch
    {
        ParameterSyntax { Parent.Parent: ConstructorDeclarationSyntax or TypeDeclarationSyntax } parameter => IsContext(model, parameter),
        _ => false,
    };

    /// <summary>
    /// A resolver called with the context as its type argument or as a <c>typeof</c> argument, a
    /// parameter bound from DI by attribute, or a parameter of a minimal-API handler (<c>Map*</c>), a
    /// lambda or a method group, which the endpoint binds from DI.
    /// </summary>
    private static bool ResolvesContext(SemanticModel model, SyntaxNode node) => node switch
    {
        GenericNameSyntax generic when Resolvers.Contains(generic.Identifier.ValueText) => TakesContext(model, generic),
        InvocationExpressionSyntax call when Named(call, name => Resolvers.Contains(name)) =>
            model.BoundLoosely(call) is IMethodSymbol method && method.TypeArguments.Any(IsContext)
            || call.ArgumentList.Arguments.Any(argument => argument.Expression is TypeOfExpressionSyntax { Type: var type } && IsContext(model.GetTypeInfo(type).Type)),
        InvocationExpressionSyntax call when Named(call, name => name.StartsWith("Map", StringComparison.Ordinal)) =>
            call.ArgumentList.Arguments.Any(argument =>
                model.BoundLoosely(argument.Expression) is IMethodSymbol handler && handler.Parameters.Any(parameter => IsContext(parameter.Type))),
        ParameterSyntax parameter => parameter.AttributeLists.Count > 0
            && IsContext(model, parameter)
            && model.GetDeclaredSymbol(parameter)!.GetAttributes().Any(attribute =>
                attribute.AttributeClass.IsOrDerivesFrom(typeof(FromServicesAttribute).FullName!)
                || attribute.AttributeClass.IsOrDerivesFrom(typeof(FromKeyedServicesAttribute).FullName!)),
        _ => false,
    };

    private static bool CreatesOrRegistersContext(SemanticModel model, SyntaxNode node) => node switch
    {
        BaseObjectCreationExpressionSyntax creation => IsContext(model.GetTypeInfo(creation).Type),
        GenericNameSyntax generic when Registers(generic.Identifier.ValueText) => TakesContext(model, generic),
        InvocationExpressionSyntax call when Named(call, Registers) =>
            model.BoundLoosely(call) is IMethodSymbol method && method.TypeArguments.Any(IsContext),
        _ => false,
    };

    private static bool UsesRawFactory(SemanticModel model, SyntaxNode node) =>
        node is SimpleNameSyntax and not IdentifierNameSyntax { IsVar: true }
        && node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null
        && model.BoundLoosely(node) is INamedTypeSymbol { Name: RawFactory } factory
        && factory.ContainingNamespace.ToDisplayString() == typeof(DbContext).Namespace
        && factory.TypeArguments.Any(IsContext);

    private static bool Named(InvocationExpressionSyntax call, Func<string, bool> matches) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => matches(access.Name.Identifier.ValueText),
        MemberBindingExpressionSyntax binding => matches(binding.Name.Identifier.ValueText),
        SimpleNameSyntax name => matches(name.Identifier.ValueText),
        _ => false,
    };
}
