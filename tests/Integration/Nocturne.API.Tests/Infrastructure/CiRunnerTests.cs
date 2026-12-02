using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>The rules of <see cref="CiRunners"/>, which states their reasons.</summary>
public partial class CiRunnerTests
{
    [Fact]
    public void EveryShardRunsOnARunner()
    {
        string[] shards = [.. ApiIntegrationShards.All, .. ParityShards.All];

        CiRunners.ByCollection.Keys.Should().BeEquivalentTo(shards,
            "every shard is placed on a runner, and nothing else is: an unnamed collection runs on the default");
        CiRunners.ByCollection.Values.Should().OnlyContain(runner => CiRunners.All.Contains(runner));
        CiRunners.All.Should().Contain(CiRunners.Default);
    }

    [Fact]
    public void EveryRunnerRunsAPIShards()
    {
        CiRunners.All.Should().OnlyContain(
            runner => ApiIntegrationShards.All.Any(shard => CiRunners.ByCollection[shard] == runner),
            "a runner with no API shard pays a runner's startup for little of the suite");
    }

    [Fact]
    public void TheWorkflowRunsEveryRunner()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "tests.yml"));

        var match = MatrixRunners().Match(workflow);

        match.Success.Should().BeTrue("the integration-api job lists its runners as `runner: [1, 2]`");
        match.Groups["runners"].Value.Split(',').Select(runner => int.Parse(runner.Trim()))
            .Should().BeEquivalentTo(CiRunners.All, "a runner the matrix leaves out never runs its tests");
    }

    [Fact]
    public void EachTestCarriesItsCollectionsRunner()
    {
        foreach (var (collection, runner) in CiRunners.ByCollection)
        {
            var type = typeof(CiRunnerTests).Assembly.GetTypes()
                .First(candidate => !candidate.IsAbstract && CollectionOf(candidate) == collection);

            RunnersOf(type).Should().Equal([runner.ToString()], "{0} is in {1}", type.Name, collection);
        }

        RunnersOf(typeof(CiRunnerTests)).Should().Equal([CiRunners.Default.ToString()],
            "a class in no shard runs on the default runner");
    }

    private static string? CollectionOf(Type type) =>
        type.GetCustomAttributesData()
            .Where(data => data.AttributeType == typeof(CollectionAttribute))
            .Select(data => (string?)data.ConstructorArguments[0].Value)
            .SingleOrDefault();

    private static List<string> RunnersOf(Type type)
    {
        using var discoverer = new CiRunnerTestFrameworkDiscoverer(
            Reflector.Wrap(type.Assembly), new NoSourceInformation(), new NullMessageSink());
        using var sink = new DiscoverySink();

        discoverer.Find(type.FullName!, includeSourceInformation: false, sink, new DiscoveryOptions());
        sink.Finished.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("discovery of one class finishes");

        sink.TestCases.Should().NotBeEmpty();
        return [.. sink.TestCases.SelectMany(testCase => testCase.Traits[CiRunners.Trait]).Distinct()];
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".github", "workflows")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"^  integration-api:\s*$.*?^\s+runner: \[(?<runners>[\d, ]+)\]", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex MatrixRunners();

    private sealed class DiscoverySink : LongLivedMarshalByRefObject, IMessageSink, IDisposable
    {
        public List<ITestCase> TestCases { get; } = [];

        public ManualResetEventSlim Finished { get; } = new();

        public bool OnMessage(IMessageSinkMessage message)
        {
            switch (message)
            {
                case ITestCaseDiscoveryMessage discovered:
                    lock (TestCases)
                        TestCases.Add(discovered.TestCase);
                    break;
                case IDiscoveryCompleteMessage:
                    Finished.Set();
                    break;
            }

            return true;
        }

        public void Dispose() => Finished.Dispose();
    }

    private sealed class DiscoveryOptions : ITestFrameworkDiscoveryOptions
    {
        private readonly Dictionary<string, object?> _values = [];

        public TValue GetValue<TValue>(string name) =>
            _values.TryGetValue(name, out var value) ? (TValue)value! : default!;

        public void SetValue<TValue>(string name, TValue value) => _values[name] = value;
    }

    private sealed class NoSourceInformation : LongLivedMarshalByRefObject, ISourceInformationProvider
    {
        public ISourceInformation GetSourceInformation(ITestCase testCase) => new SourceInformation();

        public void Dispose()
        {
        }
    }
}
