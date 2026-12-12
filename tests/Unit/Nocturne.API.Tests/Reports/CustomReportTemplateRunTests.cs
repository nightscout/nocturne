using FluentAssertions;
using Nocturne.API.Reports;
using Xunit;

namespace Nocturne.API.Tests.Reports;

public class CustomReportTemplateRunTests
{
    [Theory]
    [InlineData("mmol", true)]
    [InlineData("mg/dl", false)]
    [InlineData(null, null)]
    [InlineData("mmol/L", null)]
    public void UseMmol_reads_the_unit_by_its_wire_name(string? units, bool? expected)
    {
        new CustomReportTemplateRun(null, null, null, units).UseMmol.Should().Be(expected);
    }
}
