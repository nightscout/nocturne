using System.Reflection;
using System.Text.RegularExpressions;
using Match = System.Text.RegularExpressions.Match;
using Nocturne.API.Services.Database;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Tests.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Database;

/// <summary>
/// A scheduled job or a startup data pass that writes a table write-back sends says what it does to rows
/// write-back already sent (<see cref="WriteBackEffectAttribute"/>): neither emits a write-back event, so the
/// upstream keeps the copy it was sent (<c>docs/postgres/write-back-effect.md</c>). Migrations are held to the
/// same rule by <c>WriteBackEffectDeclarationGuardTests</c> in the data tests, which also pin what the detector
/// (<see cref="WriteBackWrites"/>, compiled here from that project) sees in a source.
/// <para>
/// A step's source is its own file, the files of its base classes, and the files of the classes it is handed or
/// resolves: the types of its constructor, of its <c>GetRequiredService</c> calls and of its static calls, as the
/// class itself or, for an interface, the classes that implement it, since a job writes through the service it
/// resolves; and the class that declares an extension method it calls, found by the method's name. The database
/// context itself is not read: it names every table. A write two types away, a write through a type the source
/// names only by a generic argument or a string, a call to a member of a C# 14 <c>extension(...)</c> block, SQL built
/// at run time, an identity written by a class a job only calls into, and a write the detector cannot read as one
/// (see <see cref="WriteBackWrites"/>) are not seen. The reason is for the reviewer.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class WriteBackEffectJobGuardTests
{
    private static readonly Assembly Api = typeof(DatabaseStartup).Assembly;

    private static readonly Assembly Data = typeof(NocturneDbContext).Assembly;

    private static readonly Lazy<SourceIndex> Sources = new(() => SourceIndex.Of(Path.Combine(RepoTree.Root, "src")));

    /// <summary>Every step the guard holds to the rule, by a name that says what it is.</summary>
    private static IReadOnlyList<(string Name, Type Type)> Steps() =>
        [.. Jobs().Select(t => ($"job {t.Name}", t)), .. DataPasses().Select(t => ($"data pass {t.Name}", t))];

    private static IReadOnlyList<Type> Jobs() =>
        [.. Api.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IScheduledJob)))
            .Where(t => !SyncServices.Contains(SourceIndex.NameOf(t)))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)];

    /// <summary>
    /// The connector poll services and the Nightscout import (<c>MigrationRunJob</c>), out of the guard's scope:
    /// they sync a source's records into the tenant, they are not data passes, and the echo rules
    /// (<c>DecomposerBase</c>) govern how a pulled document meets a row write-back sent.
    /// </summary>
    private static readonly IReadOnlySet<string> SyncServices = new HashSet<string>(StringComparer.Ordinal)
    {
        "ConnectorBackgroundService", "NightscoutConnectorBackgroundService", "NocturneRemoteConnectorBackgroundService",
        "MigrationRunJob",
    };

    /// <summary>
    /// The jobs that may declare <see cref="WriteBackEffect.LosesSentIdentity"/>, each with the issue its reason
    /// cites. A job that rewrites an identity keeps the old one resolvable instead; the list is not a way out.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> MayLoseIdentity = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["LegacyIdCaseProfileBackfillJob"] = "#6165",
    };

    /// <summary>
    /// The types <c>DatabaseStartup.Production</c> calls an <c>…Async</c> member of under
    /// <c>ProtectKeyRing</c> and <c>RunDataPasses</c>. The reconcilers write no record table.
    /// </summary>
    private static IReadOnlyList<Type> DataPasses()
    {
        var source = File.ReadAllText(Path.Combine(
            RepoTree.Root, "src", "API", "Nocturne.API", "Services", "Database", "DatabaseStartup.cs"));
        var start = source.IndexOf("internal static DatabaseSteps Production(", StringComparison.Ordinal);
        var end = source.IndexOf("internal static IReadOnlyList<string> UnfinishedDataPasses(", start, StringComparison.Ordinal);
        var production = MigrationSourceFiles.CodeOnly(source[start..end]);
        var keyRing = production.IndexOf("ProtectKeyRing:", StringComparison.Ordinal);
        var validate = production.IndexOf("ValidateConfiguration:", keyRing, StringComparison.Ordinal);
        var passes = production.IndexOf("RunDataPasses:", validate, StringComparison.Ordinal);
        var steps = production[keyRing..validate] + production[passes..];

        return [.. PassCall.Matches(steps)
            .Select(m => m.Groups["type"].Value)
            .Distinct(StringComparer.Ordinal)
            .Select(name => Api.GetTypes().Concat(Data.GetTypes()).FirstOrDefault(t => t.Name == name && t.DeclaringType is null))
            .OfType<Type>()];
    }

    private static readonly Regex PassCall = new(@"\b(?<type>[A-Z]\w+)\s*\.\s*\w+Async\s*\(", RegexOptions.Compiled);

    [Fact]
    public void TheGuardFindsTheStepsItHolds()
    {
        Jobs().Select(t => t.Name).Should().Contain(
            ["RepairBatchCorrelationIdsJob", "LegacyIdCaseBackfillJob", "RelayPrimaryRepickJob", "RetireInvalidTreatmentsJob"]);
        DataPasses().Select(t => t.Name).Should().Contain(
            ["ConditionSchemaMigration", "MemberUsernameBackfill", "CredentialAtRestStartupTask", "KeyRingProtection"]);
    }

    [Fact]
    public void EveryStepThatWritesASendableTableDeclaresItsEffect()
    {
        var undeclared = Steps()
            .Where(step => step.Type.GetCustomAttribute<WriteBackEffectAttribute>() is null)
            .Select(step => (step.Name, Found: Sources.Value.Read(step.Type)))
            .Where(step => step.Found.Writes)
            .Select(step => $"{step.Name}: {string.Join("; ", step.Found.Evidence.Distinct())}")
            .ToList();

        string.Join("\n", undeclared).Should().BeEmpty(
            "a job or data pass whose source writes a table write-back sends carries [WriteBackEffect(kind, \"reason\")]; "
            + "see docs/postgres/write-back-effect.md");
    }

    [Fact]
    public void EveryReasonSaysSomething()
    {
        var blank = Steps()
            .Where(step => step.Type.GetCustomAttribute<WriteBackEffectAttribute>() is { } declared
                && string.IsNullOrWhiteSpace(declared.Reason))
            .Select(step => step.Name)
            .ToList();

        blank.Should().BeEmpty("a reason is what the reviewer reads");
    }

    [Fact]
    public void NoStepThatWritesAnIdentityColumnCallsItALocalChange()
    {
        var offenders = Steps()
            .Where(step => step.Type.GetCustomAttribute<WriteBackEffectAttribute>() is { } declared
                && Sources.Value.Read(step.Type).Identity
                && WriteBackWrites.Refuses(declared.Effect, identity: true))
            .Select(step => step.Name)
            .ToList();

        offenders.Should().BeEmpty(
            "a step that writes legacy_id, original_id or a fingerprint of a sendable table is "
            + "TouchesNoSentRow, ChangesIdentityKeepingUpstreamResolvable or, for a known gap that cites its issue, "
            + "LosesSentIdentity; see docs/postgres/write-back-effect.md");
    }

    /// <summary>The refold jobs rebuild these spans as new rows and keep nothing of what a row was sent as.</summary>
    [Fact]
    public void NoSinkSendsAPumpModeSpan()
    {
        StateSpanCategories.TreatmentSpans.Should().NotContain(StateSpanCategory.PumpMode);
        ActivityStateSpanMapper.ActivityCategories.Should().NotContain(StateSpanCategory.PumpMode);
    }

    [Fact]
    public void EveryLostIdentityCitesItsIssue()
    {
        var offenders = Steps()
            .Where(step => step.Type.GetCustomAttribute<WriteBackEffectAttribute>() is { Effect: WriteBackEffect.LosesSentIdentity } declared
                && !WriteBackWrites.CitesIssue(declared.Reason))
            .Select(step => step.Name)
            .ToList();

        offenders.Should().BeEmpty("a step that loses a sent identity names the open issue that tracks it, as #n");
    }

    [Fact]
    public void OnlyTheNamedJobsDeclareLosingAnIdentity_EachCitingItsIssue()
    {
        var losing = Steps()
            .Where(step => step.Type.GetCustomAttribute<WriteBackEffectAttribute>() is { Effect: WriteBackEffect.LosesSentIdentity })
            .ToList();

        losing.Where(step => !MayLoseIdentity.ContainsKey(SourceIndex.NameOf(step.Type))).Select(step => step.Name).Should().BeEmpty(
            "a job that changes an identity keeps the old upstream identity resolvable (ChangesIdentityKeepingUpstreamResolvable) "
            + "instead of declaring the loss; the jobs allowed to lose one are named in MayLoseIdentity, each with its open issue");
        MayLoseIdentity.Keys.Except(losing.Select(step => SourceIndex.NameOf(step.Type))).Should().BeEmpty(
            "an entry of MayLoseIdentity names a job that still declares LosesSentIdentity");
        losing.Where(step => !step.Type.GetCustomAttribute<WriteBackEffectAttribute>()!.Reason.Contains(MayLoseIdentity[SourceIndex.NameOf(step.Type)]))
            .Select(step => step.Name).Should().BeEmpty("the reason cites the issue the list names");
    }

    [Theory]
    [InlineData("RepairBatchCorrelationIdsJob", true)]
    [InlineData("LegacyIdCaseBackfillJob", true)]
    [InlineData("RelayPrimaryRepickJob", true)]
    [InlineData("SoftDeleteCleanupJob", true)]
    [InlineData("AuditRetentionJob", true)]
    [InlineData("OAuthCodeCleanupJob", false)]
    public void TheGuardReadsWhatRealJobsWrite(string job, bool writes)
    {
        Sources.Value.Read(Jobs().Single(t => SourceIndex.NameOf(t) == job)).Writes.Should().Be(writes);
    }

    [Fact]
    public void AJobFileThatWritesAnIdentityColumnReadsAsAnIdentityWrite_AndAFileItOnlyCallsIntoDoesNot()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job { async Task Run(Db db) { await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, x)); } }",
            ["Calling.cs"] = "class Calling { async Task Run(Db db) { Writer.Lower(db); } }",
            ["Writer.cs"] = "static class Writer { static async Task Lower(Db db) { await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, x)); } }",
        });

        var own = index.Read("Job");
        var called = index.Read("Calling");

        (own.Writes, own.Identity).Should().Be((true, true));
        (called.Writes, called.Identity).Should().Be((true, false));
    }

    [Fact]
    public void ASourceIsItsOwnFileAndTheFilesOfTheTypesItNames()
    {
        var files = Sources.Value.FilesOf(typeof(DatabaseStartup).Assembly.GetTypes()
            .Single(t => t.Name == "RepairBatchCorrelationIdsJob")).Select(Path.GetFileName).ToList();

        files.Should().Contain(["RepairBatchCorrelationIdsJob.cs", "CorrelationIdRepair.cs"],
            "the job writes through the ICorrelationIdRepair it resolves, whose implementation is its own file");
    }

    [Theory]
    [InlineData("class Job(IWorker worker) { }")]
    [InlineData("class Job { Job(IWorker worker) { } }")]
    [InlineData("class Job { void Run(IServiceProvider p) { p.GetRequiredService<IWorker>(); } }")]
    [InlineData("class Job { void Run(IServiceProvider p) { p.GetService<IWorker>(); } }")]
    public void ASourceIncludesTheClassesThatImplementAnInterfaceItIsHandedOrResolves(string job)
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = job,
            ["Worker.cs"] = "class Worker : IWorker { void Save() { } }",
            ["Contract.cs"] = "interface IWorker { }",
            ["Other.cs"] = "class Other : IUnrelated { }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs", "Worker.cs"]);
    }

    [Fact]
    public void ASourceIncludesTheClassItCallsStatically()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job { void Run() { Refold.Run(); } }",
            ["Refold.cs"] = "static class Refold { }",
            ["Unnamed.cs"] = "static class Unnamed { }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs", "Refold.cs"]);
    }

    [Fact]
    public void ASourceIncludesTheClassThatDeclaresAnExtensionMethodItCallsOnAReceiver()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job { void Run(Contexts contexts) { contexts.Purge(1); contexts.Other(); } }",
            ["Purges.cs"] = "static class Purges { public static void Purge(this Contexts contexts, int days) { } }",
            ["Others.cs"] = "static class Others { public static void Skip(this Contexts contexts) { } }",
            ["Plain.cs"] = "static class Plain { public static void Other(Contexts contexts) { } }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs", "Purges.cs"]);
    }

    [Fact]
    public void AGenericTypeIsReadUnderItsNameWithoutTheArity()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Poller.cs"] = "class Poller<TService, TConfig>(Service service) { }",
            ["Service.cs"] = "class Service { }",
        });

        index.FilesOf(typeof(Dictionary<,>)).Should().BeEmpty();
        index.FilesOf(typeof(Poller<,>)).Should().BeEquivalentTo(["Poller.cs", "Service.cs"]);
    }

    [Fact]
    public void TheSyncServicesAreNotHeldToTheRule()
    {
        Jobs().Select(SourceIndex.NameOf).Should().NotContain(SyncServices)
            .And.Contain("RepairBatchCorrelationIdsJob");
        Api.GetTypes().Select(SourceIndex.NameOf).Should().Contain(SyncServices,
            "the exclusion names jobs that exist, so a renamed poll service is not left out of the rule by a stale name");
    }

    [Fact]
    public void ASourceDoesNotReadTheDatabaseContext()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job(AppContext context) { }",
            ["AppContext.cs"] = "class AppContext : DbContext { }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs"]);
    }

    [Fact]
    public void ASourceIncludesTheClassItIsHandedAndItsBaseClass_AndNotTheClassesThatShareItsInterface()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job(Service service) : Base, IScheduledJob { }",
            ["Service.cs"] = "class Service { }",
            ["Base.cs"] = "abstract class Base { }",
            ["Contract.cs"] = "interface IScheduledJob { }",
            ["Sibling.cs"] = "class Sibling : IScheduledJob { }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs", "Service.cs", "Base.cs"]);
    }

    [Fact]
    public void ASourceDoesNotFollowAClassBeyondOneLevel()
    {
        var index = SourceIndex.OfSources(new Dictionary<string, string>
        {
            ["Job.cs"] = "class Job(Middle middle) { }",
            ["Middle.cs"] = "class Middle(Deep deep) { }",
            ["Deep.cs"] = "class Deep { }",
        });

        index.FilesOf("Job").Should().BeEquivalentTo(["Job.cs", "Middle.cs"]);
    }

    private sealed class Poller<TService, TConfig>;

    /// <summary>
    /// The source files of the repository, by the types each declares and the types each class names in its head
    /// (its base class and interfaces).
    /// </summary>
    private sealed class SourceIndex
    {
        private readonly Dictionary<string, List<Declared>> _declaredIn = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _extensionsIn = new(StringComparer.Ordinal);
        private readonly List<Declared> _classes = [];
        private readonly Dictionary<string, string> _text;

        private sealed record Declared(string Name, string File, bool Interface, string Head, HashSet<string> Bases);

        private SourceIndex(Dictionary<string, string> text)
        {
            _text = text;
            foreach (var (file, source) in text)
            {
                var code = MigrationSourceFiles.CodeOnly(source);
                foreach (Match extension in ExtensionMethod.Matches(code))
                {
                    var method = extension.Groups["method"].Value;
                    if (!_extensionsIn.TryGetValue(method, out var declaring))
                        _extensionsIn[method] = declaring = new HashSet<string>(StringComparer.Ordinal);
                    declaring.Add(file);
                }

                foreach (Match declaration in Declaration.Matches(code))
                {
                    var name = declaration.Groups["name"].Value;
                    var head = declaration.Groups["head"].Value;
                    var declared = new Declared(
                        name, file, declaration.Groups["kind"].Value == "interface", head,
                        [.. Identifier.Matches(BaseList(head)).Select(m => m.Value)]);
                    if (!_declaredIn.TryGetValue(name, out var files))
                        _declaredIn[name] = files = [];
                    files.Add(declared);
                    _classes.Add(declared);
                }
            }
        }

        public static SourceIndex Of(string root) =>
            new(RepoTree.EnumerateFiles(root, "*.cs")
                .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal))
                .ToDictionary(f => f, File.ReadAllText, StringComparer.Ordinal));

        public static SourceIndex OfSources(Dictionary<string, string> text) => new(text);

        /// <summary>What <paramref name="type"/>'s source writes; its own file is read for assignments too.</summary>
        public WriteBackWrites.Finding Read(Type type) => Read(NameOf(type));

        public WriteBackWrites.Finding Read(string name)
        {
            var own = FilesDeclaring(name);
            var found = WriteBackWrites.Finding.None;
            foreach (var file in FilesOf(name))
                found = found.Or(WriteBackWrites.InSource(_text[file], own.Contains(file)));
            return found;
        }

        public IReadOnlyList<string> FilesOf(Type type) => FilesOf(NameOf(type));

        /// <summary>The name a source declares <paramref name="type"/> under: without the arity a generic type's name ends in.</summary>
        public static string NameOf(Type type) => type.Name.Split('`')[0];

        /// <summary>
        /// The files declaring <paramref name="name"/>, the classes its head names (its base), and the classes it
        /// is handed or resolves: a type of its constructor, or of a <c>GetRequiredService</c>, which is the class
        /// itself, or the classes that implement it when it is an interface.
        /// </summary>
        public IReadOnlyList<string> FilesOf(string name)
        {
            var own = _declaredIn.TryGetValue(name, out var declared) ? declared : [];
            var files = new HashSet<string>(own.Select(d => d.File), StringComparer.Ordinal);
            foreach (var type in own)
            {
                var named = new HashSet<string>(type.Bases, StringComparer.Ordinal);
                var code = MigrationSourceFiles.CodeOnly(_text[type.File]);
                foreach (Match resolved in Resolved.Matches(code))
                    named.UnionWith(Identifier.Matches(resolved.Groups["types"].Value).Select(m => m.Value));
                foreach (Match call in StaticCall.Matches(code))
                    named.Add(call.Groups["type"].Value);
                foreach (Match call in MemberCall.Matches(code))
                    if (_extensionsIn.TryGetValue(call.Groups["method"].Value, out var declaring))
                        files.UnionWith(declaring);

                foreach (Match constructor in Constructor(name).Matches(code))
                    named.UnionWith(Identifier.Matches(constructor.Groups["parameters"].Value).Select(m => m.Value));

                foreach (var use in named.Where(n => n != name))
                {
                    if (!_declaredIn.TryGetValue(use, out var targets))
                        continue;
                    foreach (var target in targets.Where(t => !t.Bases.Contains("DbContext")))
                    {
                        if (!target.Interface)
                            files.Add(target.File);
                        else if (!type.Bases.Contains(use))
                            files.UnionWith(_classes.Where(c => !c.Interface && c.Bases.Contains(use)).Select(c => c.File));
                    }
                }
            }

            return [.. files];
        }

        private IReadOnlyList<string> FilesDeclaring(string name) =>
            _declaredIn.TryGetValue(name, out var files) ? [.. files.Select(d => d.File)] : [];

        /// <summary>The part of a declaration's head after its parameters and its colon: the base class and interfaces.</summary>
        private static string BaseList(string head)
        {
            var withoutParameters = Regex.Replace(head, @"\([^)]*\)", string.Empty);
            var colon = withoutParameters.IndexOf(':');
            return colon < 0 ? string.Empty : withoutParameters[(colon + 1)..];
        }

        private static readonly Regex Declaration = new(
            @"\b(?<kind>class|record|struct|interface)\s+(?<name>\w+)(?<head>[^{;]*)", RegexOptions.Compiled);

        private static readonly Regex Identifier = new(@"\b[A-Z]\w*", RegexOptions.Compiled);

        /// <summary>A type a source resolves from its services.</summary>
        private static readonly Regex Resolved = new(
            @"\bGet(?:Required)?(?:Keyed)?Services?\s*<(?<types>[^>()]*(?:<[^>()]*>)?[^>()]*)>", RegexOptions.Compiled);

        /// <summary>A call of a static member of a type: <c>Type.Method(</c>.</summary>
        private static readonly Regex StaticCall = new(@"\b(?<type>[A-Z]\w+)\s*\.\s*[A-Z]\w*\s*\(", RegexOptions.Compiled);

        /// <summary>A call of a method on a receiver: <c>receiver.Method(</c>, which may be an extension method.</summary>
        private static readonly Regex MemberCall = new(
            @"\.\s*(?<method>[A-Z]\w*)\s*(?:<[^<>()]*>)?\s*\(", RegexOptions.Compiled);

        /// <summary>A static method whose first parameter is <c>this</c>: an extension method, by name.</summary>
        private static readonly Regex ExtensionMethod = new(
            @"\bstatic\s+[^;{}=(]*?\b(?<method>[A-Z]\w*)\s*(?:<[^<>()]*>)?\s*\(\s*this\s", RegexOptions.Compiled);

        /// <summary>The parameters of a class's constructor, primary or declared.</summary>
        private static Regex Constructor(string name) => new(
            $@"\b{Regex.Escape(name)}\s*(?:<[^>]*>)?\s*\((?<parameters>[^)]*)\)", RegexOptions.Compiled);
    }
}
