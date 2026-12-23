using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Reports;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Models;

/// <summary>
/// A wire-named enum carries <see cref="EnumMemberAttribute"/>, which <see cref="EnumWireNames{TEnum}"/>
/// and everything built on it reads, and <see cref="JsonStringEnumMemberNameAttribute"/>, which the
/// serialiser reads. Either one alone leaves the string a caller stores or validates free to differ from the
/// string the API serves, so every member of every such enum carries both, equal, and the serialiser's string
/// parses back to the member. A report parameter enum and <see cref="ChartColor"/> are checked whether or not
/// they carry an attribute, since a report spec names their members on the wire. Those and the enums of the
/// <c>Nocturne.API.Reports</c> namespaces are serialised with default options, because neither the MVC options nor
/// <c>ReportSpecValidator.ParameterOptions</c> has a string enum converter: the enum carries its own.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class WireNamedEnumGuardTests
{
    private static readonly JsonSerializerOptions WithStringConverter = new() { Converters = { new JsonStringEnumConverter() } };

    private static bool IsWireNamed(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static).Any(f =>
            f.GetCustomAttribute<EnumMemberAttribute>() is not null
            || f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>() is not null);

    private static readonly string[] NotShipped = ["Nocturne.Alerts.Corpus", "Nocturne.Infrastructure.Data.Migrations"];

    private static IEnumerable<Assembly> NocturneAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "Nocturne.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !name!.EndsWith(".Tests", StringComparison.Ordinal)
                && !name.StartsWith("Nocturne.Tests.", StringComparison.Ordinal)
                && !NotShipped.Contains(name))
            .Select(name => Assembly.Load(name!));

    private static IEnumerable<string> ApiProjectReferences() =>
        System.Xml.Linq.XDocument
            .Load(Path.Combine(RepoTree.Root, "src", "API", "Nocturne.API", "Nocturne.API.csproj"))
            .Descendants("ProjectReference")
            .Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/')))
            .Where(name => name.StartsWith("Nocturne.", StringComparison.Ordinal));

    private static Type ElementOf(Type type) =>
        Nullable.GetUnderlyingType(type)
        ?? (type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[^1] : null)
        ?? type;

    private static IEnumerable<Type> ReportParameterEnums() =>
        typeof(ReportMark).Assembly.GetTypes()
            .Where(t => typeof(ReportDatasetParameters).IsAssignableFrom(t))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Select(p => ElementOf(ElementOf(p.PropertyType)))
            .Where(t => t.IsEnum);

    private static IEnumerable<Type> ReportEnums() =>
        typeof(ReportMark).Assembly.GetTypes()
            .Where(t => t.IsEnum && t.Namespace?.StartsWith("Nocturne.API.Reports", StringComparison.Ordinal) == true)
            .Where(IsWireNamed)
            .Concat(ReportParameterEnums())
            .Append(typeof(ChartColor));

    private static bool IsReportEnum(Type type) => ReportEnums().Contains(type);

    private static IEnumerable<Type> CheckedEnums() =>
        NocturneAssemblies()
            .SelectMany(a => a.GetTypes())
            .Where(t => t.IsEnum)
            .Where(IsWireNamed)
            .Concat(ReportEnums())
            .Distinct()
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

    public static IEnumerable<object[]> WireEnums => CheckedEnums().Select(t => new object[] { t });

    [Fact]
    public void The_guard_reaches_the_enums_of_every_layer()
    {
        var checkedTypes = CheckedEnums().ToList();

        checkedTypes.Should().Contain(typeof(ChartColor));
        checkedTypes.Should().Contain(typeof(ReportFieldKind));
        checkedTypes.Should().Contain(t => t.Assembly == typeof(EnumWireNames).Assembly);
    }

    [Fact]
    public void The_guard_reads_every_assembly_the_api_project_references()
    {
        var reached = NocturneAssemblies().Select(a => a.GetName().Name).ToList();

        reached.Should().Contain(ApiProjectReferences().Except(NotShipped));
    }

    [Theory]
    [MemberData(nameof(WireEnums))]
    public void Every_member_names_one_wire_string_in_both_attributes_and_it_parses_back(Type enumType) =>
        typeof(WireNamedEnumGuardTests)
            .GetMethod(nameof(Check), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(enumType)
            .Invoke(null, null);

    private static void Check<T>() where T : struct, Enum
    {
        Enum.GetValues<T>().Should().NotBeEmpty();
        var wireNamed = IsWireNamed(typeof(T));
        var serialiser = IsReportEnum(typeof(T)) ? new JsonSerializerOptions() : WithStringConverter;

        foreach (var member in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var value = (T)member.GetValue(null)!;
            var label = $"{typeof(T).Name}.{member.Name}";

            if (wireNamed)
            {
                var enumMember = member.GetCustomAttribute<EnumMemberAttribute>()?.Value;
                var jsonName = member.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name;
                enumMember.Should().NotBeNull("{0} has no EnumMember", label);
                jsonName.Should().NotBeNull("{0} has no JsonStringEnumMemberName", label);
                jsonName.Should().Be(enumMember, "{0} spells its two wire names differently", label);
            }

            var name = EnumWireNames<T>.Of(value);
            name.Should().Be(JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(value, serialiser)), "{0}", label);
            EnumWireNames<T>.Parse(name).Should().Be(value, "{0}", label);
        }
    }
}
