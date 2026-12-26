using Nocturne.API.Tests.Services.Seeding;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Nocturne.API.Tests.TestSuite;

public class SlowestClassesFirstTests
{
    [Fact]
    public void TheSlowestClassesStartFirstAndTheRestKeepTheDefaultOrder()
    {
        var factory = new CollectionPerClassTestCollectionFactory(
            new TestAssembly(Reflector.Wrap(typeof(SlowestClassesFirstTests).Assembly)), new NullMessageSink());
        ITestCollection[] others =
        [
            factory.Get(Reflector.Wrap(typeof(SlowestClassesFirstTests))),
            factory.Get(Reflector.Wrap(typeof(TestCategoryTraitTests))),
            factory.Get(Reflector.Wrap(typeof(DemoHostTimelineTests))),
        ];
        var slowest = SlowestClassesFirst.Slowest.Select(slow => factory.Get(Reflector.Wrap(slow.Class))).ToArray();

        var ordered = new SlowestClassesFirst()
            .OrderTestCollections([.. others, .. slowest.Reverse()])
            .ToList();

        ordered.Take(slowest.Length).Should().Equal(slowest);
        ordered.Skip(slowest.Length).Should().Equal(
            new DefaultTestCollectionOrderer().OrderTestCollections(others));
    }
}
