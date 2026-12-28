using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// xUnit's own framework, with each discovered test given a <see cref="Trait"/> trait: the CI runner of its
/// xUnit collection. A suite that CI splits across runners derives from it, names the derived class in its
/// <see cref="TestFrameworkAttribute"/>, and runs one runner's share with <c>--filter "CiRunner=&lt;runner&gt;"</c>.
/// </summary>
/// <param name="messageSink">xUnit's diagnostic sink.</param>
/// <param name="runnerOf">
/// The runner of a collection. Each test has the one runner this returns, so the runners together run the whole
/// suite once, provided that it gives the same answer in every process.
/// </param>
public abstract class CiRunnerTestFramework(IMessageSink messageSink, Func<ITestCollection, int> runnerOf)
    : XunitTestFramework(messageSink)
{
    public const string Trait = "CiRunner";

    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo) =>
        new Discoverer(assemblyInfo, SourceInformationProvider, DiagnosticMessageSink, runnerOf);

    /// <summary>The distinct runners of the tests that discovery finds in <paramref name="type"/>.</summary>
    public static IReadOnlyList<string> RunnersOf(Type type, Func<ITestCollection, int> runnerOf)
    {
        using var discoverer = new Discoverer(
            Reflector.Wrap(type.Assembly), new NoSourceInformation(), new NullMessageSink(), runnerOf);
        using var sink = new DiscoverySink();

        discoverer.Find(type.FullName!, includeSourceInformation: false, sink, new DiscoveryOptions());
        if (!sink.Finished.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException($"The discovery of {type} did not finish.");

        Assert.NotEmpty(sink.TestCases);
        return [.. sink.TestCases.SelectMany(testCase => testCase.Traits[Trait]).Distinct()];
    }

    private sealed class Discoverer(
        IAssemblyInfo assemblyInfo,
        ISourceInformationProvider sourceProvider,
        IMessageSink diagnosticMessageSink,
        Func<ITestCollection, int> runnerOf)
        : XunitTestFrameworkDiscoverer(assemblyInfo, sourceProvider, diagnosticMessageSink)
    {
        protected override bool FindTestsForType(
            ITestClass testClass,
            bool includeSourceInformation,
            IMessageBus messageBus,
            ITestFrameworkDiscoveryOptions discoveryOptions) =>
            base.FindTestsForType(
                testClass,
                includeSourceInformation,
                new RunnerTraitBus(messageBus, runnerOf(testClass.TestCollection).ToString()),
                discoveryOptions);
    }

    private sealed class RunnerTraitBus(IMessageBus inner, string runner) : IMessageBus
    {
        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestCaseDiscoveryMessage discovered)
                discovered.TestCase.Traits[Trait] = [runner];

            return inner.QueueMessage(message);
        }

        public void Dispose()
        {
        }
    }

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
