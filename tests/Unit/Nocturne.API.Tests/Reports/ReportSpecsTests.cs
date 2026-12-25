namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
public class ReportSpecsTests
{
    [Fact]
    public void An_invalid_spec_throws_with_the_validation_errors() =>
        FluentActions.Invoking(() => ReportSpecs.Spec("""{ "version": 1 }""")).Should().Throw<InvalidOperationException>().WithMessage("*panels*");
}
