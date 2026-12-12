using Nocturne.API.Reports;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// <see cref="EnumWireNames{TEnum}"/> reads a report enum's wire names into specs, catalogues and error texts.
/// That its names are the serialiser's is checked for every enum by <see cref="Models.WireNamedEnumGuardTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class ReportEnumWireNamesTests
{
    [Fact]
    public void A_name_that_no_member_has_parses_to_null()
    {
        EnumWireNames<ReportFieldKind>.Parse("TimeOfDay").Should().BeNull("the wire name is time_of_day");
        EnumWireNames<ReportFieldKind>.Parse("TIME_OF_DAY").Should().BeNull("the match is ordinal");
        EnumWireNames<ReportFieldKind>.Parse(null).Should().BeNull();
        EnumWireNames<ReportFieldKind>.Parse("time_of_day").Should().Be(ReportFieldKind.TimeOfDay);
    }

    [Fact]
    public void A_list_of_names_is_joined_by_the_separator()
    {
        EnumWireNames<ReportFieldKind>.Join([ReportFieldKind.Time, ReportFieldKind.TimeOfDay]).Should().Be("time, time_of_day");
        EnumWireNames<ReportWeekday>.Join([ReportWeekday.Mon, ReportWeekday.Tue], " ").Should().Be("Mon Tue");
    }
}
