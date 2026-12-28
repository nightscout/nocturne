using FluentAssertions;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

public class LinkedPersonTests
{
    private sealed record Person(string? Id, string? Name = null);

    private static (Person? Person, ConnectorSyncReason? Problem) Choose(string? named, params Person[] people) =>
        LinkedPerson.Choose(people, named, person => person.Id, person => person.Name);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void WithNobodyNamed_TakesTheOnlyPersonAndNeverOneOfSeveral(string? named)
    {
        Choose(named, new Person("a")).Should().Be((new Person("a"), null));
        Choose(named, new Person("a"), new Person("b")).Should().Be((null, ConnectorSyncReason.PatientNotChosen));
        Choose(named).Should().Be((null, null));
    }

    [Theory]
    [InlineData("a", "a")]
    [InlineData(" A ", "a")]
    [InlineData("bo", "b")]
    [InlineData("carl de  Vries ", "c")]
    public void WithSomebodyNamed_TakesThatPerson(string named, string id) =>
        Choose(named, new Person("a", "Ann"), new Person("b", "Bo"), new Person("c", "Carl  de Vries"))
            .Person!.Id.Should().Be(id);

    [Fact]
    public void WithSomebodyNamedWhoIsNotListed_TakesNobodyElse()
    {
        Choose("c", new Person("a", "Ann")).Should().Be((null, ConnectorSyncReason.PatientNotFound));
        Choose("c", new Person("a"), new Person("b")).Should().Be((null, ConnectorSyncReason.PatientNotFound));
        Choose("c").Should().Be((null, ConnectorSyncReason.PatientNotFound));
    }

    [Fact]
    public void ANameThatFitsTwoPeople_TakesNeither() =>
        Choose("Ann", new Person("a", "Ann"), new Person("b", "ann")).Should()
            .Be((null, ConnectorSyncReason.PatientNotChosen));

    [Fact]
    public void AnIdDecidesBeforeAnotherPersonsName() =>
        Choose("b", new Person("a", "b"), new Person("b", "Bo")).Person!.Id.Should().Be("b");

    /// <summary>An entry with no id is a person too, so it is not left out to make another the only one.</summary>
    [Fact]
    public void TwoEntriesWithOneIdAreOnePerson_AndEntriesWithNoIdAreNot()
    {
        Choose(null, new Person("a", "Ann"), new Person("a", "Ann L")).Person!.Id.Should().Be("a");
        Choose("ann l", new Person("a", "Ann"), new Person("a", "Ann L")).Person!.Id.Should().Be("a");
        Choose(null, new Person("a"), new Person(null, "Bo")).Problem.Should().Be(ConnectorSyncReason.PatientNotChosen);
        Choose(null, new Person(null, "Ann"), new Person(" ", "Bo")).Problem.Should().Be(ConnectorSyncReason.PatientNotChosen);
    }
}
